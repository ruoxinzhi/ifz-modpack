using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace IFZ.ModPack
{
    /// <summary>
    /// Runtime checks for native contracts that changed shape without changing name.
    /// The mod is compiled against one game branch but must run on both supported builds.
    /// </summary>
    internal static class NativeCompatibility
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // All three damage prefixes need the same signatures. Keep metadata only: the
        // current group, weapon and vulnerability can change even between successive hits.
        private static readonly ConditionalWeakTable<Type, DamageContract> Contracts =
            new ConditionalWeakTable<Type, DamageContract>();
        private static readonly ConditionalWeakTable<Type, DamageContract>.CreateValueCallback ReadContract =
            type => new DamageContract(type);

        private sealed class GroupGate
        {
            public MethodInfo Method;
            public Type WeaponType;
        }

        private sealed class DamageContract
        {
            public readonly Type DamageType;
            private readonly ConditionalWeakTable<Type, GroupGate> _groups = new ConditionalWeakTable<Type, GroupGate>();
            private readonly ConditionalWeakTable<Type, GroupGate>.CreateValueCallback _readGroup;

            public DamageContract(Type characterType)
            {
                _readGroup = ReadGroup;
                foreach (MethodInfo candidate in characterType.GetMethods(Instance))
                {
                    if (candidate.Name != "ReceiveDamage") continue;
                    ParameterInfo[] parameters = candidate.GetParameters();
                    if (parameters.Length >= 5
                        && parameters[4].ParameterType.FullName == "Gameplay.Units.GroupDamageType")
                    { DamageType = parameters[4].ParameterType; break; }
                }
            }

            public GroupGate GateFor(Type groupType) { return _groups.GetValue(groupType, _readGroup); }

            private GroupGate ReadGroup(Type groupType)
            {
                foreach (MethodInfo candidate in groupType.GetMethods(Instance))
                {
                    if (candidate.Name != "CanReceiveDamage" || candidate.ReturnType != typeof(bool)) continue;
                    ParameterInfo[] parameters = candidate.GetParameters();
                    if (parameters.Length < 1 || parameters.Length > 2 || parameters[0].ParameterType != DamageType) continue;
                    return new GroupGate { Method = candidate, WeaponType = parameters.Length == 2 ? parameters[1].ParameterType : null };
                }
                return new GroupGate();
            }
        }

        internal static bool DamageAllowed(object character, object attackedWith, object[] arguments)
        {
            try
            {
                if (character == null) return true;
                DamageContract contract = Contracts.GetValue(character.GetType(), ReadContract);
                // Legacy builds did not have group damage vulnerability at ReceiveDamage entry.
                if (contract.DamageType == null) return true;
                object group = GameBridge.Member(character, "IGroup");
                if (group == null) return true;
                object selected = arguments != null && arguments.Length >= 5 && arguments[4] != null
                    ? arguments[4] : Enum.Parse(contract.DamageType, "ConventionalWeapon");
                GroupGate gate = contract.GateFor(group.GetType());
                if (gate.Method == null) return true;
                object weaponId = attackedWith == null ? null : GameBridge.Member(attackedWith, "ResourceType");
                object[] args;
                if (gate.WeaponType == null) args = new[] { selected };
                else args = new[] { selected, weaponId ?? DefaultValue(gate.WeaponType) };
                object result = gate.Method.Invoke(group, args);
                return !(result is bool) || (bool)result;
            }
            catch (Exception error)
            {
                ModPackLog.Warn("native damage gate failed open: " + (error.InnerException ?? error).Message);
                return true;
            }
        }

        private static object DefaultValue(Type type)
        {
            if (type == typeof(string)) return null;
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }
}
