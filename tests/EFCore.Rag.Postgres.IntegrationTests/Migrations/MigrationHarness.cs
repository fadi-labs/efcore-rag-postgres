using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.Extensions.DependencyInjection;

using Npgsql.EntityFrameworkCore.PostgreSQL.Design.Internal;

namespace EFCore.Rag.Postgres.IntegrationTests;

// What "dotnet ef migrations add" and the following build do, in process.
internal static class MigrationHarness
{
    public const string Initial = "A1Initial";
    public const string AddRag = "A2AddRag";

    public static ScaffoldedMigration Scaffold(DbContext context, string name)
    {
        var services = new ServiceCollection();
        services.AddEntityFrameworkDesignTimeServices();
        services.AddDbContextDesignTimeServices(context);
#pragma warning disable EF1001 // The same design-time services that "dotnet ef" loads for Npgsql.
        new NpgsqlDesignTimeServices().ConfigureDesignTimeServices(services);
#pragma warning restore EF1001

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        return scope.ServiceProvider.GetRequiredService<IMigrationsScaffolder>()
            .ScaffoldMigration(name, "Scaffolded");
    }

    // Compiles the migrations with the snapshot of the last one. Fails the test on any compile error.
    public static Assembly Compile(params ScaffoldedMigration[] migrations)
    {
        var sources = migrations
            .SelectMany(m => new[] { m.MigrationCode, m.MetadataCode })
            .Append(migrations[^1].SnapshotCode)
            .Select(code => CSharpSyntaxTree.ParseText(code));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            "Scaffolded_" + Guid.NewGuid().ToString("N"),
            sources,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));

        return Assembly.Load(stream.ToArray());
    }

    public static Migration Load(DbContext context, string name)
    {
        var assembly = context.GetService<IMigrationsAssembly>();
        var type = assembly.Migrations.Single(m => m.Key.EndsWith("_" + name, StringComparison.Ordinal)).Value;

        return assembly.CreateMigration(type, context.Database.ProviderName!);
    }

    // Adds RAG to a new application and applies the migration, as a user would.
    public static async Task<Assembly> MigrateNewDatabaseAsync(
        string connectionString,
        bool productsInSales = false,
        bool restrictForeignKeys = false)
    {
        ScaffoldedMigration scaffolded;
        using (var context = new ShopContext(
            connectionString, productsInSales: productsInSales, restrictForeignKeys: restrictForeignKeys))
        {
            scaffolded = Scaffold(context, AddRag);
        }

        var assembly = Compile(scaffolded);
        await using var migrated = new ShopContext(
            connectionString,
            migrations: assembly,
            productsInSales: productsInSales,
            restrictForeignKeys: restrictForeignKeys);
        await migrated.Database.MigrateAsync();

        return assembly;
    }
}