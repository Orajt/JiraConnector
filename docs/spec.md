# SPEC: Offline Jira & Confluence Refinement Sanitizer (.NET 8 + Presidio)

## 1. Cel i kontekst bezpieczeństwa
Lokalna aplikacja CLI w **.NET 8 (C# 12)** działająca w 100% offline w warstwie przetwarzania danych (brak zewnętrznych wywołań AI). Przeznaczona dla sektora finansów publicznych (rygorystyczne wymogi RODO).

- **Licencje:** Wyłącznie licencje przyjazne korporacyjnie (MIT, Apache 2.0, BSD-3-Clause). Zakaz używania bibliotek GPL/AGPL. (Wyjątek audytowy: model `pl_core_news_lg` na licencji CC BY-SA 4.0 używany wyłącznie wewnętrznie w kontenerze).
- **Sekrety:** Tokeny i dane logowania wyłącznie w `dotnet user-secrets` lub zmiennych środowiskowych. Zakaz zapisywania sekretów w plikach konfiguracyjnych w repozytorium.
- **Sieć lokalna:** Kontenery Docker zbindowane wyłącznie na `127.0.0.1`.

## 2. Integracje Atlassian
### Jira (REST API v2 — kompatybilność Cloud i Data Center)
- Tryb `Cloud`: Basic Auth (`email:apiToken`), obsługa fallbacku z `/rest/api/2/search` na `/rest/api/2/search/jql` w razie błędu `410 Gone`.
- Tryb `DataCenter`: Header `Authorization: Bearer <PAT>`.
- Pobieranie zadań na podstawie JQL (domyślnie `status = "To Refinement"`).
- Pola: `summary`, `description`, `status`, `issuetype`, `priority`, `reporter`, `comment`, `attachment`, `remotelink` (+ konfigurowalne pole niestandardowe dla Acceptance Criteria).

### Confluence (pobieranie max do 2. poziomu)
- **Poziom 1 (L1):** Strony powiązane przez Jira Remote Links oraz URL-e Confluence wyciągnięte z opisów i komentarzy zadań.
- **Poziom 2 (L2):** Strony podlinkowane bezpośrednio w treści strony L1 (bez automatycznego zaciągania całego drzewa podstron).
- **Bezpieczniki:** Deduplikacja `pageId` w całej paczce (współdzielone strony pobierane raz), ochrona przed cyklami, konfigurowalny limit `MaxL2PagesPerL1` (domyślnie 5), opcjonalna biała lista `AllowedSpaces`.
- Linki głębsze niż L2 zamieniane na adnotację: `[Link poza zakresem eksportu (poziom >2): <Tytuł>]`.
- Konwersja XHTML → czysty Markdown (biblioteki MIT: `AngleSharp` + `ReverseMarkdown`), usuwanie makr nawigacyjnych (np. `toc`).

## 3. Silnik anonimizacji (3 warstwy + obrazy)
1. **Warstwa 1 (.NET — Metadane):** Spójna pseudonimizacja autorów i komentujących (`[Użytkownik_1]`, `[Użytkownik_2]`) w całej paczce.
2. **Warstwa 2 (.NET — Deterministyczne `[GeneratedRegex]` + sumy kontrolne):**
   - PESEL (z walidacją sumy kontrolnej), NIP (z walidacją sumy kontrolnej), REGON, IBAN/NRB (PL), numer dowodu osobistego, numer telefonu, adres e-mail.
   - **Zasada krytyczna:** `allowlist.yaml` NIGDY nie wyłącza Warstwy 2.
3. **Warstwa 3 (Docker `presidio-analyzer` na `127.0.0.1:5002`):**
   - Model `pl_core_news_lg`, próg konfigurowalny (domyślnie `0.65`), encje: `PERSON`, `LOCATION`, `NRP`, `PL_PESEL`.
   - Zewnętrzny plik `allowlist.yaml` z obsługą dopasowań dokładnych (case-insensitive) oraz wzorców Regex dla polskiej odmiany (fleksji).
   - Podmiana encji wykonywana lokalnie w .NET od końca tekstu po usunięciu nakładających się zakresów (wyższy `score` wygrywa).
4. **Obrazy (OCR + Kwarantanna):**
   - Załączniki graficzne (`.png`, `.jpg`, `.jpeg`, `.webp`) pobierane wyłącznie do pamięci RAM (bez zapisu surowego pliku na dysk).
   - Przesyłane do lokalnego kontenera `presidio-image-redactor` (`127.0.0.1:5003`, `tesseract-ocr-pol` + `pl_core_news_lg`).
   - Zapisywane po zamazaniu do `_quarantine_images/` z dopiskiem `_REDACTED`.
   - Pliki nieobrazkowe (`.pdf`, `.xlsx`, `.docx`, `.csv`, `.log`) nie są pobierane — w Markdownie wstawiany jest placeholder `[Pominięto załącznik: <nazwa> — sprawdź ręcznie]`.

## 4. Struktura wyjściowa
```text
output/
└── YYYY-MM-DD/
    ├── _redaction_report.md
    ├── _quarantine_images/
    │   ├── Jira/<KEY>/<plik>_REDACTED.png
    │   └── Confluence/<ID>_<Slug>/<plik>_REDACTED.png
    └── ready_for_claude/
        ├── _index.md
        ├── Jira/
        │   └── <KEY>/
        │       ├── <KEY>_task.md
        │       ├── <KEY>_comments.md
        │       └── images/
        └── Confluence/
            └── <ID>_<Slug>/
                ├── CONF-<ID>_page.md
                ├── CONF-<ID>_comments.md
                └── images/