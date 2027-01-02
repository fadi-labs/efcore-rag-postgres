using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EFCore.Rag.Postgres.Tests;

// The groups of ADR 0005. The source is compiled rather than the DLL read, so that uses inside method bodies
// and uses of constants, which the compiler copies, are seen too.
public class DependencyRuleTests
{
    private const string Internal = "EFCore.Rag.Postgres.Internal";

    // Group, and the other groups that it may use.
    private static readonly Dictionary<string, string[]> MayUse = new()
    {
        ["Model"] = [],
        ["Migrations"] = ["Model"],
        ["Setup"] = ["Model", "Migrations"],
        ["Chunking"] = [],
        ["Embedding"] = ["Model", "Setup"],
        ["Indexing"] = ["Model", "Setup", "Chunking", "Embedding"],
        ["Search"] = ["Model", "Setup", "Embedding"],
    };

    private static readonly string[] NotForChunking = ["Microsoft.EntityFrameworkCore", "Npgsql", "Pgvector"];

    // The source generators do not run here, so the methods that they implement have no body.
    private static readonly string[] GeneratorAttributes =
    [
        "Microsoft.Extensions.Logging.LoggerMessageAttribute",
        "System.Text.RegularExpressions.GeneratedRegexAttribute",
    ];

    [Fact]
    public void The_source_follows_the_dependency_rules()
        => Assert.Empty(Check(PackageSources()));

    [Fact]
    public void A_forbidden_use_in_a_method_body_fails()
    {
        var violations = Check(
            Sample("Indexing", "internal static class Indexer { public static void Run() { } }"),
            Sample("Chunking", "internal class Chunker { void Split() => Indexing.Indexer.Run(); }"));

        Assert.Equal(["Chunker in 'Chunking' uses Indexer in 'Indexing'."], violations);
    }

    [Fact]
    public void A_forbidden_use_of_a_constant_fails()
    {
        var violations = Check(
            Sample("Model", "internal static class Names { public const string Column = \"c\"; }"),
            Sample("Chunking", "internal class Chunker { string Name() { return Model.Names.Column; } }"));

        Assert.Equal(["Chunker in 'Chunking' uses Names in 'Model'."], violations);
    }

    [Fact]
    public void A_forbidden_type_reached_through_var_fails()
    {
        var violations = Check(
            Sample("Setup", "internal class Registration { }"),
            Sample("Model", "internal static class Models { public static Setup.Registration Find() => new(); }"),
            Sample("Chunking", "internal class Chunker { void Split() { var found = Model.Models.Find(); } }"));

        Assert.Contains("Chunker in 'Chunking' uses Registration in 'Setup'.", violations);
    }

    [Fact]
    public void A_group_without_a_list_fails()
    {
        var violations = Check(Sample("Reranking", "internal class Reranker { }"));

        Assert.Equal(["Reranker is in the group 'Reranking', which has no list of what it may use."], violations);
    }

    [Fact]
    public void An_internal_type_outside_the_groups_fails()
    {
        var violations = Check(
            new Source("Helper.cs", "namespace EFCore.Rag.Postgres; internal class Helper { }"));

        Assert.Equal(["Helper is internal, so it needs a group."], violations);
    }

    // Both separators, because the paths of the real source use the one of the operating system.
    [Theory]
    [InlineData("Internal/Chunking/Splitter.cs", "Chunking", "Indexing")]
    [InlineData(@"Internal\Chunking\Splitter.cs", "Chunking", "Indexing")]
    [InlineData("Internal/Splitter.cs", null, "Chunking")]
    public void A_namespace_that_does_not_match_the_folder_fails(string path, string? folder, string declared)
    {
        var violations = Check(new Source(path, $"namespace {Internal}.{declared}; internal class Splitter {{ }}"));

        var expected = folder is null ? Internal : $"{Internal}.{folder}";
        Assert.Equal(
            [$"{path.Replace('\\', '/')} should declare the namespace '{expected}', but declares '{Internal}.{declared}'."],
            violations);
    }

    [Fact]
    public void Public_root_types_and_listed_groups_are_allowed()
    {
        var violations = Check(
            new Source("Result.cs", "namespace EFCore.Rag.Postgres; public class Result { }"),
            Sample("Model", "internal static class Names { public const string Column = \"c\"; }"),
            Sample("Migrations", "internal class Generator { object Run() => Model.Names.Column + new Result(); }"),
            Sample("Chunking", "internal class Chunker { Result Split() => new(); }"));

        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore.DbContext")]
    [InlineData("Npgsql.NpgsqlConnection")]
    [InlineData("Pgvector.Vector")]
    public void Chunking_cannot_use_the_database_libraries(string type)
    {
        var violations = Check(Sample("Chunking", $"internal class Chunker {{ object? Run() => typeof({type}); }}"));

        Assert.Equal([$"Chunker in 'Chunking' uses {type}."], violations);
    }

    [Fact]
    public void An_unresolved_name_fails()
    {
        var violations = Check(Sample("Chunking", "internal class Chunker { void Split() => Missing.Run(); }"));

        Assert.Contains(violations, violation => violation.Contains("CS0103"));
    }

    [Fact]
    public void A_partial_method_that_no_known_generator_implements_fails()
    {
        var violations = Check(Sample("Chunking", "internal partial class Chunker { private static partial int Run(); }"));

        Assert.Contains(violations, violation => violation.Contains("CS8795"));
    }

    [Fact]
    public void Finding_no_source_files_fails()
        => Assert.Equal(["No source files were found."], Check());

    private static Source Sample(string group, string code)
        => new($"{group}.cs", $"namespace {Internal}.{group}; {code}");

    // The source of the core package, with the global usings that its build generated for this framework.
    private static Source[] PackageSources()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var root = output;
        while (!File.Exists(Path.Combine(root.FullName, "EFCore.Rag.slnx")))
        {
            root = root.Parent ?? throw new InvalidOperationException("The repository root was not found.");
        }

        var project = Path.Combine(root.FullName, "src", "EFCore.Rag.Postgres");
        var files = Directory.GetFiles(project, "*.cs", SearchOption.AllDirectories)
            .Where(file => Path.GetRelativePath(project, file).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .ToList();
        if (files.Count == 0)
        {
            return [];
        }

        // The output folder is bin/<configuration>/<framework>.
        files.Add(Path.Combine(
            project, "obj", output.Parent!.Name, output.Name, "EFCore.Rag.Postgres.GlobalUsings.g.cs"));

        // Relative, so that the folder check sees the paths as the project has them.
        return [.. files.Select(file => new Source(Path.GetRelativePath(project, file), File.ReadAllText(file)))];
    }

    // Returns what breaks the rules, including every compile error: a name that does not resolve could hide a use.
    private static List<string> Check(params Source[] sources)
    {
        if (sources.Length == 0)
        {
            return ["No source files were found."];
        }

        var compilation = Compile(sources);
        var violations = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error
                && !IsMissingGenerator(compilation, diagnostic))
            .Select(diagnostic => diagnostic.ToString())
            .ToList();

        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            CheckNamespace(model, tree, violations);
            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>()
                .Where(node => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
            {
                CheckType(model, declaration, violations);
            }
        }

        return [.. violations.Distinct()];
    }

    private static CSharpCompilation Compile(Source[] sources)
    {
        // The symbols and language version that the SDK uses for the framework these tests run on.
        var version = Environment.Version.Major;
        List<string> symbols = ["NET", $"NET{version}_0", "TRACE", "DEBUG"];
        symbols.AddRange(Enumerable.Range(5, version - 4).Select(major => $"NET{major}_0_OR_GREATER"));
        Assert.True(LanguageVersionFacts.TryParse($"{version + 4}.0", out var language));
        var options = new CSharpParseOptions(language, preprocessorSymbols: symbols);

        // Everything this test runs with, except the package itself, whose types come from the source.
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) != "EFCore.Rag.Postgres.dll")
            .Select(path => MetadataReference.CreateFromFile(path));

        return CSharpCompilation.Create(
            "DependencyRules",
            sources.Select(source => CSharpSyntaxTree.ParseText(source.Text, options, source.Path)),
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    // CS8795 is "partial method must have an implementation part".
    private static bool IsMissingGenerator(CSharpCompilation compilation, Diagnostic diagnostic)
    {
        if (diagnostic.Id != "CS8795" || diagnostic.Location.SourceTree is not { } tree)
        {
            return false;
        }

        var method = tree.GetRoot().FindNode(diagnostic.Location.SourceSpan)
            .FirstAncestorOrSelf<MethodDeclarationSyntax>();

        return method is not null
            && compilation.GetSemanticModel(tree).GetDeclaredSymbol(method)!.GetAttributes()
                .Any(attribute => GeneratorAttributes.Contains(attribute.AttributeClass?.ToDisplayString()));
    }

    // A file under Internal/ declares the namespace of its folder, so that the folder shows the group.
    private static void CheckNamespace(SemanticModel model, SyntaxTree tree, List<string> violations)
    {
        var path = tree.FilePath.Split('/', '\\');
        if (path[0] != "Internal")
        {
            return;
        }

        var expected = string.Join('.', path[1..^1].Prepend(Internal));
        var declared = string.Join("', '", tree.GetRoot().DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()
            .Select(node => model.GetDeclaredSymbol(node)!.ToDisplayString()));
        if (declared != expected)
        {
            violations.Add(
                $"{string.Join('/', path)} should declare the namespace '{expected}', but declares '{declared}'.");
        }
    }

    private static void CheckType(SemanticModel model, MemberDeclarationSyntax declaration, List<string> violations)
    {
        var type = (INamedTypeSymbol)model.GetDeclaredSymbol(declaration)!;
        var group = GroupOf(type);
        if (group is null)
        {
            if (!IsPublic(type))
            {
                violations.Add($"{type.Name} is internal, so it needs a group.");
            }

            return;
        }

        if (!MayUse.TryGetValue(group, out var allowed))
        {
            violations.Add($"{type.Name} is in the group '{group}', which has no list of what it may use.");
            return;
        }

        foreach (var used in UsedTypes(model, declaration))
        {
            if (!SymbolEqualityComparer.Default.Equals(used.ContainingAssembly, model.Compilation.Assembly))
            {
                var assembly = used.ContainingAssembly?.Name ?? "";
                if (group == "Chunking"
                    && NotForChunking.Any(name => assembly.StartsWith(name, StringComparison.Ordinal)))
                {
                    violations.Add($"{type.Name} in '{group}' uses {used.ToDisplayString()}.");
                }

                continue;
            }

            var usedGroup = GroupOf(used);
            if (usedGroup is null)
            {
                if (!IsPublic(used))
                {
                    violations.Add($"{type.Name} in '{group}' uses {used.Name}, which is internal and in no group.");
                }
            }
            else if (usedGroup != group && !allowed.Contains(usedGroup))
            {
                violations.Add($"{type.Name} in '{group}' uses {used.Name} in '{usedGroup}'.");
            }
        }
    }

    // Every type that a declaration names, has as the type of an expression (also behind "var"), or takes a
    // member from.
    private static HashSet<INamedTypeSymbol> UsedTypes(SemanticModel model, SyntaxNode declaration)
    {
        HashSet<INamedTypeSymbol> types = new(SymbolEqualityComparer.Default);

        foreach (var node in declaration.DescendantNodesAndSelf())
        {
            var symbol = model.GetSymbolInfo(node).Symbol;
            Add(symbol as ITypeSymbol ?? symbol?.ContainingType);

            var info = model.GetTypeInfo(node);
            Add(info.Type);
            Add(info.ConvertedType);
        }

        return types;

        void Add(ITypeSymbol? type)
        {
            if (type is IArrayTypeSymbol array)
            {
                Add(array.ElementType);
            }
            // Anonymous types have no declaration of their own. "notnull" is reported as an error type, and a name
            // that does not resolve is already a compile error.
            else if (type is INamedTypeSymbol { IsAnonymousType: false, TypeKind: not TypeKind.Error } named
                && types.Add(named.OriginalDefinition))
            {
                Add(named.ContainingType);
            }

            if (type is INamedTypeSymbol generic)
            {
                foreach (var argument in generic.TypeArguments)
                {
                    Add(argument);
                }
            }
        }
    }

    private static string? GroupOf(ITypeSymbol type)
    {
        var name = type.ContainingNamespace?.ToDisplayString() ?? "";

        return name.StartsWith(Internal + ".", StringComparison.Ordinal)
            ? name[(Internal.Length + 1)..].Split('.')[0]
            : null;
    }

    private static bool IsPublic(ITypeSymbol type)
        => type.DeclaredAccessibility == Accessibility.Public
            && (type.ContainingType is null || IsPublic(type.ContainingType));

    private sealed record Source(string Path, string Text);
}