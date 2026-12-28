using JiraConnector.Cli.Models.Anonymization;
using JiraConnector.Cli.PiiEngine;
using Xunit;

namespace JiraConnector.Tests.PiiEngine;

public sealed class DeterministicRedactorTests
{
    private readonly DeterministicRedactor _redactor = new();

    [Theory]
    [InlineData("44051401359")] // 1944-05-14 valid
    [InlineData("02270803624")] // 2002-07-08 valid
    [InlineData("81820100019")] // 1881-02-01 valid (checksum = 9)
    public void Pesel_ValidChecksumAndDate_IsRedacted(string pesel)
    {
        var summary = new RedactionSummary();
        var input = $"Numer PESEL klienta: {pesel}.";

        var result = _redactor.Redact(input, "PROJ-1", "Description", summary);

        Assert.Equal("Numer PESEL klienta: [PESEL].", result);
        Assert.DoesNotContain(pesel, result, StringComparison.Ordinal);
        var record = Assert.Single(summary.Records);
        Assert.Equal(RedactionLayer.Layer2Deterministic, record.Layer);
        Assert.Equal("PESEL", record.EntityType);
        Assert.DoesNotContain(pesel, record.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("12345678901")] // synthetic invalid checksum — MUST NOT match
    [InlineData("44051401358")] // wrong checksum
    [InlineData("02270803620")] // wrong checksum
    [InlineData("99133200019")] // impossible month/day even if checksum computed
    [InlineData("00023000013")] // invalid date Feb 30
    public void Pesel_InvalidChecksumOrDate_IsNotRedacted(string pesel)
    {
        Assert.False(DeterministicRedactor.IsValidPesel(pesel));

        var summary = new RedactionSummary();
        var input = $"Niepoprawny PESEL: {pesel}.";

        var result = _redactor.Redact(input, "PROJ-1", "Description", summary);

        Assert.Equal(input, result);
        Assert.Empty(summary.Records);
    }

    [Theory]
    [InlineData("5260250274")]
    [InlineData("526-025-02-74")]
    [InlineData("526-02-50-274")]
    [InlineData("526 025 02 74")]
    [InlineData("526-104-08-28")]
    [InlineData("5261040828")]
    [InlineData("PL5260250274")]
    [InlineData("PL 526-025-02-74")]
    public void Nip_ValidChecksumFormats_IsRedacted(string nip)
    {
        var summary = new RedactionSummary();
        var input = $"Faktura dla NIP {nip} została wystawiona.";

        var result = _redactor.Redact(input, "PROJ-2", "Description", summary);

        Assert.Equal("Faktura dla NIP [NIP] została wystawiona.", result);
        var record = Assert.Single(summary.Records);
        Assert.Equal(RedactionLayer.Layer2Deterministic, record.Layer);
        Assert.Equal("NIP", record.EntityType);
    }

    [Theory]
    [InlineData("5260250275")]     // wrong check digit
    [InlineData("526-025-02-79")]  // wrong check digit
    [InlineData("0000000000")]     // all zeros
    [InlineData("1234567890")]     // invalid mod 11 == 10 or mismatch
    public void Nip_InvalidChecksum_IsNotRedacted(string nip)
    {
        Assert.False(DeterministicRedactor.IsValidNip(nip));

        var summary = new RedactionSummary();
        var input = $"Błędny NIP: {nip}.";

        var result = _redactor.Redact(input, "PROJ-2", "Description", summary);

        Assert.Equal(input, result);
        Assert.Empty(summary.Records);
    }

    [Theory]
    [InlineData("123456785")]      // valid 9-digit REGON
    [InlineData("12345678512347")] // valid 14-digit REGON
    public void Regon_Valid9And14Digits_IsRedacted(string regon)
    {
        var summary = new RedactionSummary();
        var input = $"Podmiot REGON: {regon}.";

        var result = _redactor.Redact(input, "PROJ-3", "Description", summary);

        Assert.Equal("Podmiot REGON: [REGON].", result);
        var record = Assert.Single(summary.Records);
        Assert.Equal(RedactionLayer.Layer2Deterministic, record.Layer);
        Assert.Equal("REGON", record.EntityType);
    }

    [Theory]
    [InlineData("123456789")]      // invalid 9-digit (also must NOT be misclassified as phone)
    [InlineData("123456786")]      // invalid 9-digit check digit
    [InlineData("000000000")]      // all zeros
    [InlineData("12345678512340")] // invalid 14-digit check digit
    [InlineData("12345678612347")] // invalid first 9 digits inside 14-digit
    public void Regon_InvalidChecksum_IsNotRedacted(string regon)
    {
        Assert.False(DeterministicRedactor.IsValidRegon(regon));

        var summary = new RedactionSummary();
        var input = $"REGON: {regon}.";

        var result = _redactor.Redact(input, "PROJ-3", "Description", summary);

        Assert.Equal(input, result);
        Assert.Empty(summary.Records);
    }

    [Theory]
    [InlineData("PL61109010140000071219812874")]
    [InlineData("PL61 1090 1014 0000 0712 1981 2874")]
    [InlineData("PL 61 1090 1014 0000 0712 1981 2874")]
    [InlineData("pl61 1090 1014 0000 0712 1981 2874")]
    [InlineData("61 1090 1014 0000 0712 1981 2874")]
    [InlineData("61109010140000071219812874")]
    public void PolishIbanAndNrb_ValidMod97_IsRedactedInFull(string iban)
    {
        var summary = new RedactionSummary();
        var input = $"Przelew na rachunek {iban} gotowy.";

        var spans = _redactor.DetectSpans(input);
        var span = Assert.Single(spans);
        Assert.Equal(iban, input[span.Start..span.End]);

        var result = _redactor.Redact(input, "PROJ-4", "Description", summary);
        Assert.Equal("Przelew na rachunek [IBAN] gotowy.", result);
        var record = Assert.Single(summary.Records);
        Assert.Equal(RedactionLayer.Layer2Deterministic, record.Layer);
        Assert.Equal("IBAN", record.EntityType);
    }

    [Theory]
    [InlineData("PL62109010140000071219812874")]
    [InlineData("PL00 1090 1014 0000 0712 1981 2874")]
    [InlineData("62 1090 1014 0000 0712 1981 2874")]
    public void PolishIbanAndNrb_InvalidMod97_IsNotRedacted(string iban)
    {
        Assert.False(DeterministicRedactor.IsValidPolishIbanOrNrb(iban));

        var summary = new RedactionSummary();
        var input = $"Błędny rachunek: {iban}.";

        var result = _redactor.Redact(input, "PROJ-4", "Description", summary);

        Assert.Equal(input, result);
        Assert.Empty(summary.Records);
    }

    [Theory]
    [InlineData("ABC 123456")]
    [InlineData("ABC123456")]
    [InlineData("ABS123456")]
    [InlineData("ABS 123456")]
    [InlineData("ABS-123456")]
    public void PolishIdCard_MatchesPatternWithWordBoundariesIncludingSyntheticIds(string idCard)
    {
        var summary = new RedactionSummary();
        var input = $"Seria i numer dowodu: {idCard}.";

        var result = _redactor.Redact(input, "PROJ-5", "Description", summary);

        Assert.Equal("Seria i numer dowodu: [DOWOD_OSOBISTY].", result);
        var record = Assert.Single(summary.Records);
        Assert.Equal(RedactionLayer.Layer2Deterministic, record.Layer);
        Assert.Equal("PL_ID_CARD", record.EntityType);
    }

    [Theory]
    [InlineData("AB1234567")]   // 2 letters + 7 digits
    [InlineData("ABCD123456")]  // 4 letters + 6 digits
    [InlineData("ABC12345")]    // only 5 digits
    [InlineData("ABC1234567")]  // 7 digits
    [InlineData("abc 123456")]  // lowercase prefix
    [InlineData("Zwykły tekst")]
    public void PolishIdCard_NonMatchingFormats_AreNotRedacted(string inputFragment)
    {
        var summary = new RedactionSummary();
        var input = $"Pole: {inputFragment}.";

        var result = _redactor.Redact(input, "PROJ-5", "Description", summary);

        Assert.Equal(input, result);
        Assert.Empty(summary.Records);
    }

    [Theory]
    [InlineData("+48 601 202 303")]
    [InlineData("+48 501 234 567")]
    [InlineData("+48501234567")]
    [InlineData("+48-501-234-567")]
    [InlineData("0048 501 234 567")]
    [InlineData("+48 22 123 45 67")]
    [InlineData("(22) 123-45-67")]
    [InlineData("22 123 45 67")]
    [InlineData("501 234 567")]
    [InlineData("501-234-567")]
    [InlineData("501234567")]
    public void Phone_ValidPolishAndInternationalFormats_IsRedacted(string phone)
    {
        var summary = new RedactionSummary();
        var input = $"Kontakt: {phone} w godzinach pracy.";

        var result = _redactor.Redact(input, "PROJ-6", "Description", summary);

        Assert.Equal("Kontakt: [TELEFON] w godzinach pracy.", result);
        var record = Assert.Single(summary.Records);
        Assert.Equal(RedactionLayer.Layer2Deterministic, record.Layer);
        Assert.Equal("PHONE", record.EntityType);
    }

    [Fact]
    public void Phone_Bare9DigitLandlineWithTelLabel_IsRedacted()
    {
        var summary = new RedactionSummary();
        var result = _redactor.Redact("Proszę dzwonić tel. 221234567.", "PROJ-6", "Description", summary);

        Assert.Equal("Proszę dzwonić tel. [TELEFON].", result);
    }

    [Theory]
    [InlineData("jan.kowalski@example.pl")]
    [InlineData("jan.kowalski@example.gov.pl")]
    [InlineData("user+tag@sub.domain.org")]
    [InlineData("a_b-c@mf.gov.pl")]
    public void Email_ValidAddresses_IsRedacted(string email)
    {
        var summary = new RedactionSummary();
        var input = $"Napisz na {email} w sprawie zgłoszenia.";

        var result = _redactor.Redact(input, "PROJ-7", "Description", summary);

        Assert.Equal("Napisz na [EMAIL] w sprawie zgłoszenia.", result);
        var record = Assert.Single(summary.Records);
        Assert.Equal(RedactionLayer.Layer2Deterministic, record.Layer);
        Assert.Equal("EMAIL", record.EntityType);
    }

    [Theory]
    [InlineData("ul. Długa 14/5, 80-827 Gdańsk")]
    [InlineData("Marszałkowska 10, 00-590 Warszawa")]
    [InlineData("ul. Jana Pawła II 29/10, 00-867 Warszawa")]
    [InlineData("al. Jerozolimskie 123A, 02-017 Warszawa")]
    public void PolishAddress_FullStreetPostalAndCity_IsRedactedInFull(string address)
    {
        var summary = new RedactionSummary();
        var input = $"Adres: {address}";

        var spans = _redactor.DetectSpans(input);
        var span = Assert.Single(spans);
        Assert.Equal(address, input[span.Start..span.End]);
        Assert.Equal("ADDRESS", span.EntityType);

        var result = _redactor.Redact(input, "PROJ-8", "Description", summary);
        Assert.Equal("Adres: [ADRES]", result);
    }

    [Theory]
    [InlineData("Kwota do zapłaty: 1 450,00 PLN")]
    [InlineData("Organ: Urząd Skarbowy w Olsztynie")]
    [InlineData("Formularz: Walidacja danych")]
    public void CurrencyAmountsAndInstitutionNames_AreNotTouchedByLayer2(string text)
    {
        var summary = new RedactionSummary();
        var result = _redactor.Redact(text, "PROJ-8", "Description", summary);

        Assert.Equal(text, result);
        Assert.Empty(summary.Records);
    }

    [Fact]
    public void MultipleEntitiesInOneText_AreAllRedactedWithoutCorruptingEachOther()
    {
        var summary = new RedactionSummary();
        const string pesel = "44051401359";
        const string nip = "526-104-08-28";
        const string regon = "123456785";
        const string iban = "PL 61 1090 1014 0000 0712 1981 2874";
        const string idCard = "ABC 123456";
        const string phone = "+48 601 202 303";
        const string email = "jan.kowalski@example.gov.pl";
        const string address = "ul. Długa 14/5, 80-827 Gdańsk";

        var input = $"PESEL {pesel}, NIP {nip}, REGON {regon}, IBAN {iban}, dowód {idCard}, tel {phone}, adres {address}, mail {email}.";
        var result = _redactor.Redact(input, "PROJ-99", "Description", summary);

        Assert.Equal(
            "PESEL [PESEL], NIP [NIP], REGON [REGON], IBAN [IBAN], dowód [DOWOD_OSOBISTY], tel [TELEFON], adres [ADRES], mail [EMAIL].",
            result);
        Assert.Equal(8, summary.Records.Count);

        // Verify zero raw PII leakage in RedactionRecord metadata.
        var allMetadata = string.Join(" ", summary.Records.Select(r => $"{r.Layer} {r.EntityType} {r.SourceId} {r.FieldName} {r.Score}"));
        foreach (var secret in new[] { pesel, nip, regon, iban, idCard, phone, email, address })
        {
            Assert.DoesNotContain(secret, result, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, allMetadata, StringComparison.Ordinal);
        }
    }
}
