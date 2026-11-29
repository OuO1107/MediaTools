using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal static class SingleFileSyntax
{
    private static int Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("必须只传入一个 C# 文件。");
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(args[0]),
            new CSharpParseOptions(LanguageVersion.CSharp14), path: args[0]);
        var errors = tree.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString()).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new {
            source = args[0], errors, error_count = errors.Length,
            boundary = "SYNTAX_ONLY_NO_TYPECHECK_NO_WINUI_EXECUTION"
        }));
        return errors.Length == 0 ? 0 : 1;
    }
}
