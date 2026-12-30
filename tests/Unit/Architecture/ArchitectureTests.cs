using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HvRDP.Tests;

[TestClass]
public sealed class ArchitectureTests
{
    private static readonly string[] TopLevelDomains = ["Contracts", "Session", "Transport", "Graphics"];

    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        ["Contracts"] = [],
        ["Graphics/Frames"] = ["Contracts"],
        ["Graphics/Codecs"] = ["Contracts", "Graphics/Frames"],
        ["Transport/Protocol"] = ["Contracts"],
        ["Graphics/Rendering"] = ["Contracts", "Graphics/Frames", "Graphics/Codecs", "Transport/Protocol"],
        ["Transport/Channels"] = ["Contracts", "Graphics/Frames", "Transport/Protocol", "Graphics/Rendering"],
        ["Transport/Connection"] = ["Contracts", "Graphics/Frames", "Transport/Protocol", "Graphics/Rendering", "Transport/Channels"],
        ["Session"] = ["Contracts", "Graphics/Frames", "Transport/Protocol", "Graphics/Rendering", "Transport/Channels", "Transport/Connection"]
    };

    private static string ResolveModule(string srcRoot, string filePath)
    {
        string[] parts = Path.GetRelativePath(srcRoot, filePath).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts[0] is "Transport" or "Graphics" && parts.Length >= 3
            ? $"{parts[0]}/{parts[1]}"
            : parts[0];
    }

    [TestMethod]
    public void ReferencesFollowModuleBoundariesAndHaveNoUnexpectedCycles()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HvRDP.slnx")))
            root = root.Parent;
        Assert.IsNotNull(root);
        var src = Path.Combine(root.FullName, "src");
        Assert.IsEmpty(Directory.GetFiles(src, "*.cs", SearchOption.TopDirectoryOnly));
        CollectionAssert.AreEquivalent(
            TopLevelDomains,
            Directory.GetDirectories(src).Select(Path.GetFileName).ToArray());
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var trees = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), options, path)).ToArray();
        var globals = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.IO;
            global using System.Linq;
            global using System.Net.Http;
            global using System.Net.Http.Json;
            global using System.Threading;
            global using System.Threading.Tasks;
            """, options);
        string assemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var references = assemblies.Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal)
                || Path.GetFileName(path).StartsWith("Microsoft.Win32.", StringComparison.Ordinal)
                || Path.GetFileName(path) == "netstandard.dll")
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("HvRDP", trees.Append(globals), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

        // The build supplies LibraryImport implementations. Only handwritten code contributes edges.
        var errors = compilation.GetDeclarationDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Id != "CS8795");
        Assert.IsEmpty(errors.ToArray(), string.Join(Environment.NewLine, errors.Take(5)));

        var modules = new Dictionary<string, string>();
        var graph = new Dictionary<string, HashSet<string>>();
        int publicTypes = 0;
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            var declaration = tree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>()
                .Single(d => d.Parent is BaseNamespaceDeclarationSyntax && d is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax);
            var owner = (INamedTypeSymbol)model.GetDeclaredSymbol(declaration)!;
            string name = owner.ToDisplayString();
            string module = ResolveModule(src, tree.FilePath);
            Assert.IsTrue(Allowed.ContainsKey(module), tree.FilePath);
            Assert.AreEqual(owner.Name, Path.GetFileName(tree.FilePath).Split('.')[0], tree.FilePath);
            Assert.IsLessThanOrEqualTo(500, File.ReadLines(tree.FilePath).Count(), tree.FilePath);
            if (!modules.TryAdd(name, module)) Assert.AreEqual(modules[name], module, name);
            if (graph.TryAdd(name, []) && owner.DeclaredAccessibility == Accessibility.Public)
            {
                Assert.AreEqual("HvRDP", owner.ContainingNamespace.ToDisplayString());
                publicTypes++;
            }

            // Collapse partial and nested types. Count actual bound members, including target-typed new().
            foreach (var node in declaration.DescendantNodes().Where(n => n is SimpleNameSyntax or ImplicitObjectCreationExpressionSyntax))
            {
                var symbol = model.GetSymbolInfo(node).Symbol;
                var target = symbol as INamedTypeSymbol ?? (symbol is IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol
                    ? symbol.ContainingType : null);
                if (target is null || !SymbolEqualityComparer.Default.Equals(compilation.Assembly, target.ContainingAssembly))
                    continue;
                while (target.ContainingType is { } outer) target = outer;
                string dependency = target.OriginalDefinition.ToDisplayString();
                if (dependency != name) graph[name].Add(dependency);
            }
        }

        Assert.AreEqual(40, publicTypes);
        CollectionAssert.AreEquivalent(Allowed.Keys.ToArray(), modules.Values.Distinct().ToArray());
        foreach (var (source, targets) in graph)
        {
            foreach (var target in targets)
            {
                // The public frame retains its concrete slot even after the session is gone.
                if (source == "HvRDP.HvRdpFrame" && target == "HvRDP.Memory.FrameBufferSlot") continue;
                string from = modules[source], to = modules[target];
                Assert.IsTrue(from == to || Allowed[from].Contains(to), $"{from} -> {to}: {source} -> {target}");
            }
        }

        var visited = new HashSet<string>();
        var path = new List<string>();
        foreach (string node in graph.Keys) Visit(node);

        void Visit(string node)
        {
            // Slot and pool form one reference-counted resource. Exempt only this exact two-node cycle.
            int index = path.IndexOf(node);
            if (index >= 0 && index == path.Count - 2 &&
                (node, path[^1]) is ("HvRDP.Memory.FrameBufferSlot", "HvRDP.Memory.FrameLeasePool")
                    or ("HvRDP.Memory.FrameLeasePool", "HvRDP.Memory.FrameBufferSlot")) return;
            Assert.IsTrue(index < 0, string.Join(" -> ", path.Append(node)));
            if (!visited.Add(node)) return;
            path.Add(node);
            foreach (string next in graph[node]) Visit(next);
            path.RemoveAt(path.Count - 1);
        }
    }
}
