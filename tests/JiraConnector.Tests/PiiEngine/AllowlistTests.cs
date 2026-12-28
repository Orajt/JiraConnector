using JiraConnector.Cli.PiiEngine;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JiraConnector.Tests.PiiEngine;

public sealed class AllowlistTests
{
    private readonly AllowlistLoader _loader = new(NullLogger<AllowlistLoader>.Instance);

    [Fact]
    public void ExactMatches_AreCaseInsensitive()
    {
        const string yaml = """
            exact:
              - "Jira"
              - "ePUAP"
              - "REST API"
            regex: []
            """;

        var compiled = AllowlistLoader.Compile(_loader.ParseYaml(yaml));

        Assert.True(compiled.IsAllowed("Jira"));
        Assert.True(compiled.IsAllowed("jira"));
        Assert.True(compiled.IsAllowed("JIRA"));
        Assert.True(compiled.IsAllowed("  epuap  "));
        Assert.True(compiled.IsAllowed("rest api"));
        Assert.False(compiled.IsAllowed("Jan Kowalski"));
    }

    [Theory]
    [InlineData("ePUAP")]
    [InlineData("ePUAP-ie")]
    [InlineData("epuap-u")]
    [InlineData("ePUAP-em")]
    [InlineData("KSeF")]
    [InlineData("KSeF-u")]
    [InlineData("ksef-ie")]
    [InlineData("NBP")]
    [InlineData("Elixir")]
    [InlineData("Elixiru")]
    [InlineData("Rejestr")]
    [InlineData("Rejestru")]
    [InlineData("Rejestrowi")]
    [InlineData("Rejestrem")]
    [InlineData("Rejestrze")]
    [InlineData("Budżet")]
    [InlineData("budżetu")]
    [InlineData("budżetem")]
    [InlineData("budżecie")]
    [InlineData("Płatnik")]
    [InlineData("Płatnika")]
    [InlineData("płatnikiem")]
    [InlineData("Urząd Skarbowy w Olsztynie")]
    [InlineData("Urzędu Skarbowego w Olsztynie")]
    [InlineData("Ministerstwo Finansów")]
    [InlineData("Finansów")]
    [InlineData("Formularz")]
    [InlineData("Walidacja")]
    [InlineData("Telefon kontaktowy")]
    public void RegexAndExactMatches_SupportPolishInflectionFromRepoAllowlist(string term)
    {
        var repoAllowlistPath = FindRepoAllowlistPath();
        var compiled = _loader.LoadFromFile(repoAllowlistPath);

        Assert.True(compiled.IsAllowed(term), $"Expected '{term}' to be allowed by allowlist.yaml.");
    }

    [Fact]
    public void ContextSpanMatching_SuppressesCityInsideTaxOfficeButNotOutside()
    {
        var repoAllowlistPath = FindRepoAllowlistPath();
        var compiled = _loader.LoadFromFile(repoAllowlistPath);

        const string taxOfficeText = "Wniosek złożono do Urząd Skarbowy w Olsztynie przez Jan Kowalski.";
        var olsztynStart = taxOfficeText.IndexOf("Olsztynie", StringComparison.Ordinal);
        var janStart = taxOfficeText.IndexOf("Jan Kowalski", StringComparison.Ordinal);

        Assert.True(compiled.IsSpanAllowed(taxOfficeText, olsztynStart, olsztynStart + "Olsztynie".Length));
        Assert.False(compiled.IsSpanAllowed(taxOfficeText, janStart, janStart + "Jan Kowalski".Length));

        const string plainCityText = "Jan Kowalski mieszka w Olsztynie.";
        var plainOlsztynStart = plainCityText.IndexOf("Olsztynie", StringComparison.Ordinal);
        Assert.False(compiled.IsSpanAllowed(plainCityText, plainOlsztynStart, plainOlsztynStart + "Olsztynie".Length));
    }

    [Fact]
    public void MultiWordExactPhrase_SuppressesPartialMatchInsidePhrase()
    {
        var repoAllowlistPath = FindRepoAllowlistPath();
        var compiled = _loader.LoadFromFile(repoAllowlistPath);

        const string text = "Telefon kontaktowy: +48 601 202 303";
        Assert.True(compiled.IsSpanAllowed(text, 0, "Telefon".Length));
    }

    [Fact]
    public void RegexMatches_RequireFullSpanToAvoidSuppressingEmbeddedPerson()
    {
        const string yaml = """
            exact:
              - "US"
            regex:
              - '(?i)\bePUAP(?:-[a-złąćęłńóśźż]+)?\b'
            """;

        var compiled = AllowlistLoader.Compile(_loader.ParseYaml(yaml));

        Assert.True(compiled.IsAllowed("ePUAP-ie"));
        Assert.False(compiled.IsAllowed("Jan Kowalski w ePUAP-ie"));
        Assert.False(compiled.IsAllowed("Jan Kowalski z US"));
    }

    [Fact]
    public void MissingAllowlistFile_ReturnsEmptyAllowlistFailSafe()
    {
        var compiled = _loader.LoadFromFile("/nonexistent/path/missing-allowlist.yaml");

        Assert.Equal(0, compiled.ExactCount);
        Assert.Equal(0, compiled.RegexCount);
        Assert.False(compiled.IsAllowed("Jira"));
    }

    private static string FindRepoAllowlistPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "allowlist.yaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not locate repository allowlist.yaml.");
    }
}
