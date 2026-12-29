using System;
using System.Reflection;
using System.Reflection.Emit;

namespace IFZ.ModPack
{
    // Cache accessors, never values: a scene can enter and leave a transition in one frame.
    internal sealed class SceneFlag
    {
        private static volatile SceneFlag _started;
        internal readonly FieldInfo Field;
        internal readonly Func<bool> Read;

        internal static Func<bool> GameStarted(FieldInfo field)
        {
            var reader = _started;
            if (reader == null || !ReferenceEquals(reader.Field, field))
                _started = reader = new SceneFlag(field);
            return reader.Read;
        }

        internal SceneFlag(FieldInfo field)
        {
            Field = field;
            if (!field.IsPublic || !field.IsStatic || field.IsLiteral || field.FieldType != typeof(bool)) return;
            try
            {
                var method = new DynamicMethod("Read" + field.Name, typeof(bool), Type.EmptyTypes, field.Module);
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Volatile);
                il.Emit(OpCodes.Ldsfld, field);
                il.Emit(OpCodes.Ret);
                Read = (Func<bool>)method.CreateDelegate(typeof(Func<bool>));
            }
            catch (Exception) { /* Each caller retains its original reflection fallback. */ }
        }
    }
}
