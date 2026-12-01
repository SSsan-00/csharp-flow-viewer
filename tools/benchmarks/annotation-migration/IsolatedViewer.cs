using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Flow.Desktop;

// The historical binaries predate configurable paths. Redirect only their four path constants
// before constructing a window. Their serializers, readers, analysis and UI remain unmodified.
internal static class IsolatedViewer
{
    public static void Redirect(string root)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        var window = typeof(MainWindow);
        Set(window.Assembly.GetType("Flow.Desktop.Theme", true)!, "Settings", "theme");
        Set(window.Assembly.GetType("Flow.Desktop.TraceSettings", true)!, "<SettingsPath>k__BackingField", "trace-exclusions.json");
        Set(window, "FileStatesDirectory", "file-states");
        Set(window, "ProjectStatePath", "last-project.json");
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(root, "webview"));

        void Set(Type type, string fieldName, string relative)
        {
            // These initializers compute path strings and palettes. No preference file is opened.
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            var field = type.GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new MissingFieldException(type.FullName, fieldName);
            if (field.FieldType != typeof(string)) throw new InvalidOperationException(fieldName);
            var method = new DynamicMethod("SetIsolatedPath", typeof(void), [typeof(string)], type, true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stsfld, field);
            il.Emit(OpCodes.Ret);
            var path = Path.Combine(root, relative);
            method.CreateDelegate<Action<string>>()(path);
            if (!Equals(field.GetValue(null), path)) throw new IOException("Profile isolation failed for " + fieldName);
        }
    }
}
