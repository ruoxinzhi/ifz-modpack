using System;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Runtime checks for native contracts that changed shape without changing name.
    /// The mod is compiled against one game branch but must run on both supported builds.
    /// </summary>
    internal static class NativeCompatibility
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal static bool DamageAllowed(object character, object attackedWith, object[] arguments)
        {
            try
            {
                if (character == null) return true;
                MethodInfo receive = null;
                foreach (MethodInfo candidate in character.GetType().GetMethods(Instance))
                {
                    if (candidate.Name != "ReceiveDamage") continue;
                    ParameterInfo[] parameters = candidate.GetParameters();
                    if (parameters.Length >= 5
                        && parameters[4].ParameterType.FullName == "Gameplay.Units.GroupDamageType")
                    { receive = candidate; break; }
                }
                // Legacy builds did not have group damage vulnerability at ReceiveDamage entry.
                if (receive == null) return true;

                object group = GameBridge.Member(character, "IGroup");
                if (group == null) return true;
                Type damageType = receive.GetParameters()[4].ParameterType;
                object selected = arguments != null && arguments.Length >= 5 && arguments[4] != null
                    ? arguments[4] : Enum.Parse(damageType, "ConventionalWeapon");
                MethodInfo allowed = null;
                foreach (MethodInfo candidate in group.GetType().GetMethods(Instance))
                {
                    ParameterInfo[] parameters = candidate.GetParameters();
                    if (candidate.Name != "CanReceiveDamage" || candidate.ReturnType != typeof(bool)
                        || parameters.Length < 1 || parameters.Length > 2
                        || parameters[0].ParameterType != damageType) continue;
                    allowed = candidate; break;
                }
                if (allowed == null) return true;
                object weaponId = attackedWith == null ? null : GameBridge.Member(attackedWith, "ResourceType");
                ParameterInfo[] check = allowed.GetParameters();
                object[] args;
                if (check.Length == 1) args = new[] { selected };
                else args = new[] { selected, weaponId ?? DefaultValue(check[1].ParameterType) };
                object result = allowed.Invoke(group, args);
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
