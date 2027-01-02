using EFCore.Rag.Postgres.Internal.Migrations;
using EFCore.Rag.Postgres.Internal.Model;

using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.Rag.Postgres.Internal.Setup;

internal sealed class RagOptionsExtension : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    // Npgsql registers its generator with TryAdd and AddScoped is last-wins here,
    // so this one is used whichever extension is applied first.
    public void ApplyServices(IServiceCollection services)
        => services
            .AddScoped<IMigrationsSqlGenerator, RagMigrationsSqlGenerator>()
            .AddSingleton<IConventionSetPlugin, RagModelConvention>()
            .AddSingleton<IInterceptor, RagSearchGuard>();

    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "using RAG ";

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) => debugInfo["Rag"] = "1";
    }
}