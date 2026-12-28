using JiraConnector.Cli.PiiEngine;
using Xunit;

namespace JiraConnector.Tests.PiiEngine;

public sealed class MetadataPseudonymizerTests
{
    [Fact]
    public void Pseudonymize_MapsSameIdentityConsistentlyIgnoringCaseAndWhitespace()
    {
        var pseudonymizer = new MetadataPseudonymizer();

        var first = pseudonymizer.Pseudonymize("Jan Kowalski");
        var second = pseudonymizer.Pseudonymize("Anna Nowak");
        var firstAgain = pseudonymizer.Pseudonymize("  jan kowalski  ");

        Assert.Equal("[Użytkownik_1]", first);
        Assert.Equal("[Użytkownik_2]", second);
        Assert.Equal("[Użytkownik_1]", firstAgain);
        Assert.Equal(2, pseudonymizer.PseudonymizedCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Pseudonymize_BlankInput_ReturnsEmptyAndDoesNotIncrementCount(string? rawName)
    {
        var pseudonymizer = new MetadataPseudonymizer();

        Assert.Equal(string.Empty, pseudonymizer.Pseudonymize(rawName));
        Assert.Equal(0, pseudonymizer.PseudonymizedCount);
    }

    [Fact]
    public void Reset_ClearsMappingsAndResetsCounter()
    {
        var pseudonymizer = new MetadataPseudonymizer();
        Assert.Equal("[Użytkownik_1]", pseudonymizer.Pseudonymize("Jan Kowalski"));

        pseudonymizer.Reset();

        Assert.Equal(0, pseudonymizer.PseudonymizedCount);
        Assert.Equal("[Użytkownik_1]", pseudonymizer.Pseudonymize("Anna Nowak"));
    }
}
