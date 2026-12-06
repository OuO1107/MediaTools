#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

// 只检查加载与签名，不调用 App 构造或任何 WinUI/业务方法。
internal static class InspectStartupTypes
{
    private static int Main(string[] args)
    {
        const BindingFlags declaredMembers = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        string[] paths = File.ReadAllLines(args[1]);
        Dictionary<string, string> dependencyPathsBySimpleName = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            AssemblyName name = AssemblyName.GetAssemblyName(path);
            dependencyPathsBySimpleName.TryAdd(name.Name!, path);
        }
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            if (!dependencyPathsBySimpleName.TryGetValue(name.Name!, out string? path)) return null;
            Console.WriteLine("RESOLVE " + name + " => " + path);
            return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        };
        int failed = 0;
        try
        {
            Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(args[0]);
            Console.WriteLine("ASSEMBLY " + assembly.FullName);
            foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
                Console.WriteLine("REFERENCE " + reference);
            if (args.Length > 2)
            {
                Assembly notify = AssemblyLoadContext.Default.LoadFromAssemblyPath(args[2]);
                RuntimeHelpers.RunModuleConstructor(notify.ManifestModule.ModuleHandle);
                Console.WriteLine("NOTIFY_MODULE_INITIALIZER_PASS " + notify.GetName().Name);
            }
            foreach (string name in new[] { "MediaTools.WinUI.App", "MediaTools.WinUI.MainWindow",
                "MediaTools.WinUI.TrayApplicationIcon", "MediaTools.WinUI.AccentResources" })
            {
                try
                {
                    Type type = assembly.GetType(name, throwOnError: true)!;
                    Console.WriteLine("TYPE " + type.FullName + " BASE " + type.BaseType);
                    foreach (FieldInfo field in type.GetFields(declaredMembers))
                        Console.WriteLine("FIELD " + type.FullName + "." + field.Name + " : " + field.FieldType);
                    foreach (MethodInfo method in type.GetMethods(declaredMembers))
                    {
                        _ = method.ReturnType;
                        _ = method.GetParameters().Select(p => p.ParameterType).ToArray();
                    }
                    Console.WriteLine("TYPE_PASS " + name);
                }
                catch (Exception error)
                {
                    failed++;
                    Console.WriteLine("TYPE_FAIL " + name + Environment.NewLine + error);
                }
            }
        }
        catch (Exception error)
        {
            failed++;
            Console.WriteLine("LOAD_FAIL " + error);
        }
        Console.WriteLine("TYPE_LOAD_FAILURES=" + failed);
        return failed == 0 ? 0 : 1;
    }
}
