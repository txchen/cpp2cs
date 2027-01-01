using System.Reflection;
using Xunit;

namespace Cpp2Cs.Tests;

sealed class CatalogTheoryAttribute : TheoryAttribute;

public class CatalogCoverage
{
    [Fact]
    public void UrpMigrationReportsEachAssetCodeOnceAtItsBinding()
    {
        using var project = new AssetMetadataAuditTests();
        var results = project.AuditLegacyUrpBindings();
        Assert.Equal(new[]
        {
            "URP_FREEFORM_TESSELLATION_DISABLED",
            "URP_LIGHT2D_FALLOFF_OFFSET_IGNORED",
            "URP_POINT_LIGHT_COOKIE_MIGRATION_LOSS",
            "URP_RENDERER_FEATURE_UNBOUND"
        }, results.Select(i => i.Code));
        Assert.All(results, item => Assert.StartsWith("HIGH:", item.Detail));
    }

    [Fact]
    public void EveryReportingCodeHasADiscriminator()
    {
        var methods = typeof(CatalogCoverage).Assembly.GetTypes().SelectMany(t => t.GetMethods()).Where(m => m.GetCustomAttribute<CatalogTheoryAttribute>() != null);
        var exercised = methods.SelectMany(m => m.GetCustomAttributes<InlineDataAttribute>().SelectMany(data => data.GetData(m)).SelectMany(row => row.Skip(m.GetParameters().Length - 1).Cast<string>())).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(81, exercised.Length);
        Assert.Equal(exercised, ParityCatalog.Rules.Keys.Order(StringComparer.Ordinal));
    }
}
