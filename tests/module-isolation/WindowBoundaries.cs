using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text.RegularExpressions;

internal static class WindowBoundaries
{
    internal static string[] Verify(string root)
    {
        var src = Path.Combine(root, "src");
        var trees = new List<SyntaxTree>();
        foreach (string path in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(path);
            var tree = CSharpSyntaxTree.ParseText(text, path: path);
            if (Path.GetFileName(path).StartsWith("MainWindow", StringComparison.Ordinal) ||
                tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Any(c => c.Identifier.ValueText == "MainWindow"))
                trees.Add(tree);
        }
        var files = trees.Select(t => t.FilePath).Order(StringComparer.Ordinal).ToArray();
        var doc = Path.Combine(root, "docs/development/mainwindow-boundaries.md");
        var listed = Regex.Matches(File.ReadAllText(doc), @"\(\.\./\.\./(src/[^)]+\.cs)\)")
            .Select(m => Path.GetFullPath(m.Groups[1].Value, root)).Order(StringComparer.Ordinal).ToArray();
        if (files.Length == 0 || !files.SequenceEqual(listed))
            throw new InvalidOperationException("Check duplicate or missing window entries: " +
                string.Join(", ", files.Except(listed).Concat(listed.Except(files))));

        var probe = CSharpSyntaxTree.ParseText("""
            using Disk = System.IO.File;
            class Probe {
                string File => "view";
                void Run() {
                    _ = File.Length;
                    Disk
                       .ReadAllText("x");
                    System.IO.Directory.CreateDirectory("x");
                    System.Diagnostics.Process.Start("x");
                    _ = new System.Net.Http.HttpClient();
                    _settingsSession
                        .Save();
                    _ = "File.Delete";
                    // File.Delete("x");
                }
            }
            """);
        var imports = CSharpSyntaxTree.ParseText("global using System.IO; global using System.Net.Http;");
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("WindowAudit", trees.Append(imports).Append(probe), refs);
        if (Violations(compilation.GetSemanticModel(probe)).Count() != 5)
            throw new InvalidOperationException("Window boundary probe failed");
        foreach (var tree in trees)
            foreach (var violation in Violations(compilation.GetSemanticModel(tree)))
                throw new InvalidOperationException($"Window side effect at {violation.GetLocation().GetLineSpan()} {violation}");
        Console.WriteLine($"PASS window inventory and direct side effects ({files.Length} files)");
        return files;
    }

    private static IEnumerable<SyntaxNode> Violations(SemanticModel model)
    {
        foreach (var node in model.SyntaxTree.GetRoot().DescendantNodes())
        {
            if (node is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax)) continue;
            if (node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } &&
                member.Name.Identifier.ValueText == "Save" && member.Expression.ToString() == "_settingsSession")
            {
                yield return node;
                continue;
            }
            if (model.GetSymbolInfo(node).Symbol is not IMethodSymbol method) continue;
            string? owner = method.ContainingType?.ToDisplayString();
            if (owner is "System.IO.File" or "System.IO.Directory"
                or "System.IO.FileStream" or "System.IO.FileInfo" or "System.IO.DirectoryInfo"
                or "System.Net.Http.HttpClient" ||
                (owner == "System.Diagnostics.Process" &&
                    method.Name is "Start" or "Kill" or "WaitForExit"))
                yield return node;
        }
    }
}
