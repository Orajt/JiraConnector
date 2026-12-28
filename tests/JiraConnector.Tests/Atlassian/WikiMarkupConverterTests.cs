using JiraConnector.Cli.Atlassian;
using Xunit;

namespace JiraConnector.Tests.Atlassian;

public sealed class WikiMarkupConverterTests
{
    private readonly WikiMarkupConverter _converter = new();

    [Fact]
    public void ConvertMarkdownToJiraWiki_ConvertsHeadingsAndInlineFormatting()
    {
        const string markdown = """
            # Tytul
            ## Podtytul

            Tekst **pogrubiony**, *kursywa*, ***oba***, ~~skreslony~~ oraz `var a = *b*;`.
            """;

        var wiki = _converter.ConvertMarkdownToJiraWiki(markdown);

        Assert.Contains("h1. Tytul", wiki);
        Assert.Contains("h2. Podtytul", wiki);
        Assert.Contains("*pogrubiony*", wiki);
        Assert.Contains("_kursywa_", wiki);
        Assert.Contains("*_oba_*", wiki);
        Assert.Contains("-skreslony-", wiki);
        Assert.Contains("{{var a = *b*;}}", wiki);
    }

    [Fact]
    public void ConvertMarkdownToJiraWiki_ConvertsCodeBlocksListsLinksImagesTablesQuotesAndHr()
    {
        const string markdown = """
            ```csharp
            public void Test() {}
            ```

            - Punkt 1
              - Podpunkt 1.1
            1. Krok 1
               1. Podkrok 1.1

            Zobacz [dokumentacje](https://example.gov.pl/docs) i ![diagram](images/d.png).

            | Kolumna A | Kolumna B |
            | --- | --- |
            | **wartosc** | `kod` |

            > Pierwsza linia cytatu
            > Druga linia cytatu

            ---
            """;

        var wiki = _converter.ConvertMarkdownToJiraWiki(markdown);

        Assert.Contains("{code:csharp}\npublic void Test() {}\n{code}", wiki);
        Assert.Contains("* Punkt 1", wiki);
        Assert.Contains("** Podpunkt 1.1", wiki);
        Assert.Contains("# Krok 1", wiki);
        Assert.Contains("## Podkrok 1.1", wiki);
        Assert.Contains("[dokumentacje|https://example.gov.pl/docs]", wiki);
        Assert.Contains("!images/d.png!", wiki);
        Assert.Contains("||Kolumna A||Kolumna B||", wiki);
        Assert.Contains("|*wartosc*|{{kod}}|", wiki);
        Assert.Contains("{quote}\nPierwsza linia cytatu\nDruga linia cytatu\n{quote}", wiki);
        Assert.Contains("----", wiki);
    }

    [Fact]
    public void ConvertMarkdownToJiraWiki_EmptyInput_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, _converter.ConvertMarkdownToJiraWiki(string.Empty));
    }
}
