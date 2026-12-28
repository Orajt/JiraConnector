using JiraConnector.Cli.Export;
using Xunit;

namespace JiraConnector.Tests.Export;

public sealed class PlaceholderScannerTests
{
    private readonly PlaceholderScanner _scanner = new();

    [Theory]
    [InlineData("[Użytkownik_1]")]
    [InlineData("[Użytkownik_42]")]
    [InlineData("[PESEL]")]
    [InlineData("[PL_PESEL]")]
    [InlineData("[NIP]")]
    [InlineData("[REGON]")]
    [InlineData("[IBAN]")]
    [InlineData("[NRB]")]
    [InlineData("[PL_ID_CARD]")]
    [InlineData("[DOWOD_OSOBISTY]")]
    [InlineData("[DOWOD]")]
    [InlineData("[ADRES]")]
    [InlineData("[TELEFON]")]
    [InlineData("[PHONE]")]
    [InlineData("[EMAIL]")]
    [InlineData("[PERSON]")]
    [InlineData("[LOCATION]")]
    [InlineData("[NRP]")]
    [InlineData("[Pominięto załącznik: dokument.pdf — sprawdź ręcznie]")]
    [InlineData("[Link poza zakresem eksportu (poziom >2): Archiwalna specyfikacja]")]
    [InlineData("[TODO]")]
    [InlineData("[TODO: uzupełnić AC]")]
    [InlineData("[TBD]")]
    [InlineData("[TBD: do ustalenia]")]
    public void ScanText_DetectsUnresolvedPlaceholder(string placeholder)
    {
        var markdown = $"Pierwsza linia.\nDruga linia zawiera {placeholder} tutaj.\nTrzecia linia.";

        var violations = _scanner.ScanText(markdown, "PROJ-1_task.md");

        var violation = Assert.Single(violations);
        Assert.Equal("PROJ-1_task.md", violation.FilePath);
        Assert.Equal(2, violation.LineNumber);
        Assert.Equal(placeholder, violation.PlaceholderToken);
    }

    [Fact]
    public void ScanText_ReportsMultipleViolationsWithAccurateLineNumbers()
    {
        var markdown = """
            # Zadanie
            Zgłaszający: [Użytkownik_1]
            Opis poprawny
            Numer [PESEL] oraz [NIP]
            """;

        var violations = _scanner.ScanText(markdown, "test.md");

        Assert.Equal(3, violations.Count);
        Assert.Equal((2, "[Użytkownik_1]"), (violations[0].LineNumber, violations[0].PlaceholderToken));
        Assert.Equal((4, "[PESEL]"), (violations[1].LineNumber, violations[1].PlaceholderToken));
        Assert.Equal((4, "[NIP]"), (violations[2].LineNumber, violations[2].PlaceholderToken));
    }

    [Fact]
    public void ScanText_AllowsCleanRefinedMarkdown()
    {
        var markdown = """
            ---
            type: jira_issue
            key: PROJ-100
            ---

            # Poprawnie zrefinowane zadanie

            Zobacz [dokumentację](https://example.local/docs) oraz tablicę `items[0]`.

            ## Kryteria akceptacji
            - [x] Walidacja pola formularza
            - [ ] Testy jednostkowe
            """;

        var violations = _scanner.ScanText(markdown, "PROJ-100_task.md");

        Assert.Empty(violations);
    }

    [Fact]
    public void ScanText_EmptyContentReturnsNoViolations()
    {
        Assert.Empty(_scanner.ScanText(string.Empty, "empty.md"));
    }
}
