using System.Reflection;
using Xunit;

namespace Cpp2Cs.Tests;

sealed class CatalogTheoryAttribute : TheoryAttribute;

public class CatalogCoverage
{
    [Fact]
    public void EveryReportingCodeHasADiscriminator()
    {
        var methods = typeof(CatalogCoverage).Assembly.GetTypes().SelectMany(t => t.GetMethods()).Where(m => m.GetCustomAttribute<CatalogTheoryAttribute>() != null);
        var exercised = methods.SelectMany(m => m.GetCustomAttributes<InlineDataAttribute>().SelectMany(data => data.GetData(m)).SelectMany(row => row.Skip(m.GetParameters().Length - 1).Cast<string>())).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(60, exercised.Length);
        Assert.Equal(exercised, ParityCatalog.Rules.Keys.Order(StringComparer.Ordinal));
    }
}
