# PLAN: Offline Jira & Confluence Refinement Sanitizer (.NET 10 + Presidio)

## 1. Architektura systemu

Aplikacja CLI w **.NET 10 (C# 14)** przetwarzająca w 100% lokalnie (offline w warstwie NLP/OCR) zadania Jira oraz powiązane strony Confluence na potrzeby refinementu, z zachowaniem wymogów RODO dla sektora finansów publicznych.

```text
┌────────────────────────────────────────────────────────────────────────────┐
│                        JiraConnector.Cli (.NET 10)                         │
│                                                                            │
│  [CLI: fetch | approve | publish]                                          │
│     │                                                                      │
│     ├─► Atlassian Layer                                                    │
│     │     ├─ JiraClient (REST API v2: Cloud Basic + 410 fallback / DC PAT) │
│     │     ├─ ConfluenceClient (L1/L2, deduplikacja, AngleSharp + RevMD)    │
│     │     └─ WikiMarkupConverter (Markdown ──► Jira Wiki Markup)           │
│     │                                                                      │
│     ├─► PII & Anonymization Layer (RAM-only dla obrazów)                   │
│     │     ├─ Warstwa 1: MetadataPseudonymizer ([Użytkownik_1], ...)        │
│     │     ├─ Warstwa 2: DeterministicRedactor ([GeneratedRegex]+checksums) │
│     │     ├─ Warstwa 3: PresidioClient + AllowlistLoader (allowlist.yaml)  │
│     │     └─ Warstwa 4: Image OCR Redaction (byte[] w RAM ──► _REDACTED)   │
│     │                                                                      │
│     └─► Export & Publish Layer                                             │
│           ├─ MarkdownExporter (YAML frontmatter, _index.md, raport bez PII)│
│           ├─ QuarantineService (_quarantine_images/ ──► ready_for_claude/) │
│           ├─ PlaceholderScanner (blokada nieusuniętych tokenów PII)        │
│           └─ PublishService (--dry-run, Jira write-back, published/)       │
└──────────────────────────┬──────────────────────────────┬──────────────────┘
                           │ HTTP (tylko 127.0.0.1)       │ HTTP (tylko 127.0.0.1)
                           ▼                              ▼
           ┌───────────────────────────────┐  ┌──────────────────────────────┐
           │ Docker: presidio-analyzer     │  │ Docker: presidio-image-      │
           │ 127.0.0.1:5002                │  │ redactor  127.0.0.1:5003     │
           │ spaCy pl_core_news_lg         │  │ tesseract-ocr-pol +          │
           │ (CC BY-SA 4.0, wewn. kontener)│  │ pl_core_news_lg              │
           └───────────────────────────────┘  └──────────────────────────────┘
```

### Kluczowe wymagania bezpieczeństwa i konfiguracji
- **Domyślny JQL:** `status IN ("ToRefinement", "ToDo")` (konfigurowalny w `appsettings.json` oraz nadpisywany flagą `--jql`).
- **Sekrety:** Wyłącznie przez `dotnet user-secrets` (`UserSecretsId`: `e7b4a9d2-6c31-4f8a-9b1e-2d5c8a7f4e10`) lub zmienne środowiskowe z prefiksem `JIRACONNECTOR_` (np. `JIRACONNECTOR_Jira__ApiToken`, `JIRACONNECTOR_Jira__PersonalAccessToken`). Zero sekretów w repozytorium.
- **Sieć lokalna Docker:** Porty kontenerów zbindowane wyłącznie na `127.0.0.1:5002:3000` oraz `127.0.0.1:5003:3000`.
- **Zero wycieku PII:** Logi konsolowe oraz `_redaction_report.md` zawierają wyłącznie statystyki zagregowane (warstwa, typ encji, identyfikator zadania/strony, pole, opcjonalny score) — **nigdy** surowe wycięte wartości ani fragmenty tekstu.
- **Zero surowych obrazów na dysku:** Załączniki graficzne (`.png`, `.jpg`, `.jpeg`, `.webp`) są pobierane wyłącznie do `byte[]` w RAM-ie i przesyłane bezpośrednio do `presidio-image-redactor`. Na dysk trafia dopiero wersja po zamazaniu (`_REDACTED`) w `_quarantine_images/`.

---

## 2. Rozłączna macierz własności plików per sub-agent

Projekt jest podzielony tak, aby `docker-nlp` oraz `atlassian` pracowały **w pełni równolegle** bez żadnego wspólnego pliku.

| Sub-agent | Zależności | Własność plików (wyłączny zapis) | Zakres i odpowiedzialność |
| :--- | :--- | :--- | :--- |
| `architect` | — | `JiraConnector.sln`, `.gitignore`, `allowlist.yaml`, `docs/PLAN.md`, `src/JiraConnector.Cli/JiraConnector.Cli.csproj`, `src/JiraConnector.Cli/appsettings.json`, `src/JiraConnector.Cli/Program.cs` (szkielet), `src/JiraConnector.Cli/Models/**`, `tests/JiraConnector.Tests/JiraConnector.Tests.csproj` | Architektura, szkielet `.NET 10`, modele, opcje, kontrakty/interfejsy, `allowlist.yaml`. |
| `docker-nlp` | `architect` | `docker/docker-compose.yml`, `docker/analyzer/Dockerfile`, `docker/analyzer/nlp-pl.yaml`, `docker/image-redactor/Dockerfile` | Kontenery Presidio PL + Tesseract zbindowane wyłącznie na `127.0.0.1`. **Równolegle z `atlassian`.** |
| `atlassian` | `architect` | `src/JiraConnector.Cli/Atlassian/**`, `tests/JiraConnector.Tests/Atlassian/**` | `JiraClient`, `ConfluenceClient`, `ConfluenceHtmlConverter`, `WikiMarkupConverter`, rejestracja DI + testy jednostkowe Atlassian. **Równolegle z `docker-nlp`.** |
| `pii-engine` | `docker-nlp`, `atlassian` | `src/JiraConnector.Cli/PiiEngine/**`, `tests/JiraConnector.Tests/PiiEngine/**` | `AllowlistLoader`, `MetadataPseudonymizer`, `DeterministicRedactor`, `PresidioClient`, `AnonymizerPipeline`, rejestracja DI + testy jednostkowe PII. |
| `exporter-cli` | `pii-engine` | `src/JiraConnector.Cli/Export/**`, `src/JiraConnector.Cli/Program.cs` (finalne podpięcie DI i CLI), `tests/JiraConnector.Tests/Export/MarkdownExporterTests.cs`, `tests/JiraConnector.Tests/Export/PlaceholderScannerTests.cs` | `MarkdownExporter`, `QuarantineService`, `PlaceholderScanner`, `PublishService`, `CliCommands` (`fetch`, `approve`, `publish`). |
| `code-reviewer` | `exporter-cli` | *(tylko odczyt — zero edycji plików)* | Przegląd całego repozytorium vs `docs/spec.md` i `docs/PLAN.md`; werdykt `APPROVED` lub lista zadań dla `fixer`. |
| `fixer` | `code-reviewer` / `security-qa` | *(wyłącznie pliki wskazane w raporcie defektów)* | Realizacja poprawek z przeglądu + weryfikacja `dotnet build` / `dotnet test`. |
| `security-qa` | `code-reviewer` (`APPROVED`) | `tests/JiraConnector.Tests/Export/SecurityAuditTests.cs` | Audyt licencji (zero GPL/AGPL), testy bezpieczeństwa RODO (brak PII w logach/raporcie, obrazy w RAM-ie), uruchomienie pełnej suity `dotnet test`. |

---

## 3. Kontrakty i specyfikacja warstw

Wspólne modele i interfejsy znajdują się w `src/JiraConnector.Cli/Models/`:
- **Konfiguracja (`Models/Configuration/`):** `AtlassianAuthMode`, `JiraOptions`, `ConfluenceOptions`, `PresidioOptions`, `ExportOptions`.
- **Jira (`Models/Jira/`):** `JiraIssueModel`, `JiraCommentModel`, `JiraAttachmentModel`, `JiraRemoteLinkModel`.
- **Confluence (`Models/Confluence/`):** `ConfluencePageModel`, `ConfluenceCommentModel`, `ConfluenceAttachmentModel`, `ConfluenceFetchResult`.
- **Anonimizacja (`Models/Anonymization/`):** `AllowlistConfig`, `RedactionLayer`, `PresidioEntityMatch`, `RedactionRecord`, `RedactionSummary`, `RedactedImageResult`.
- **Eksport i publikacja (`Models/Export/`):** `ExportBundle`, `QuarantineEntry`, `PlaceholderViolation`, `PublishResult`.
- **Kontrakty (`Models/Contracts/`):**
  - `IJiraClient` — `FetchIssuesAsync`, `DownloadAttachmentToMemoryAsync`, `UpdateIssueDescriptionAsync`, `AddCommentAsync`.
  - `IConfluenceClient` — `FetchLinkedPagesAsync`, `DownloadAttachmentToMemoryAsync`.
  - `IWikiMarkupConverter` — `ConvertMarkdownToJiraWiki`.
  - `IPresidioClient` — `AnalyzeTextAsync`, `RedactImageAsync`, `IsHealthyAsync`.
  - `IAnonymizerPipeline` — `SanitizeBundleAsync`, `AnonymizeTextAsync`.
  - `IMarkdownExporter` — `ExportAsync`.
  - `IQuarantineService` — `ListPendingImages`, `ApproveImagesAsync`.
  - `IPlaceholderScanner` — `ScanText`.
  - `IPublishService` — `PublishAsync`.

### 3.1. `docker-nlp` (`docker/**`)
- `docker/docker-compose.yml`:
  - `presidio-analyzer`: porty `"127.0.0.1:5002:3000"`, `healthcheck` na `/health`, montowanie `nlp-pl.yaml`.
  - `presidio-image-redactor`: porty `"127.0.0.1:5003:3000"`, `healthcheck` na `/health`, konfiguracja OCR dla języka polskiego (`pol`).
- `docker/analyzer/Dockerfile` + `docker/analyzer/nlp-pl.yaml`:
  - Bazowy obraz `mcr.microsoft.com/presidio-analyzer` z doinstalowanym modelem `pl_core_news_lg` (spaCy) oraz konfiguracją `nlp_engine_name: spacy`, `lang_code: pl`.
- `docker/image-redactor/Dockerfile`:
  - Bazowy obraz `mcr.microsoft.com/presidio-image-redactor` z `tesseract-ocr-pol` oraz `pl_core_news_lg`.

### 3.2. `atlassian` (`src/JiraConnector.Cli/Atlassian/**`)
- **`JiraClient : IJiraClient`**:
  - Autoryzacja: `Cloud` -> `Basic base64(email:apiToken)`; `DataCenter` -> `Bearer <PAT>`.
  - Paginacja po JQL (domyślnie `JiraOptions.DefaultJql` = `status IN ("ToRefinement", "ToDo")`).
  - Fallback Cloud: w razie odpowiedzi HTTP `410 Gone` na `/rest/api/2/search` automatyczne przełączenie na `/rest/api/2/search/jql`.
  - Pobierane pola: `summary`, `description`, `status`, `issuetype`, `priority`, `reporter`, `comment`, `attachment`, plus `AcceptanceCriteriaFieldId` (jeśli skonfigurowane) oraz osobne zapytanie po `remotelink` (`/rest/api/2/issue/{key}/remotelink`).
  - `DownloadAttachmentToMemoryAsync`: pobiera bajty wyłącznie do `byte[]` w RAM-ie z respektowaniem `MaxAttachmentSizeBytes`.
  - `UpdateIssueDescriptionAsync` / `AddCommentAsync`: zapis Jira Wiki Markup dla komendy `publish`.
- **`ConfluenceClient : IConfluenceClient`**:
  - Ekstrakcja stron L1 z `JiraIssueModel.RemoteLinks` oraz URL-i Confluence w `Description` i `Comments`.
  - Pobieranie stron L2 linkowanych bezpośrednio w treści L1 (bez automatycznego pobierania podstron/dzieci).
  - Globalny zbiór odwiedzonych `pageId` (deduplikacja w całej paczce i ochrona przed cyklami).
  - Limit `MaxL2PagesPerL1` (domyślnie `5`) oraz opcjonalna biała lista `AllowedSpaces`.
  - Linki głębsze niż L2 zamieniane na `[Link poza zakresem eksportu (poziom >2): <Tytuł>]`.
  - Pobieranie komentarzy strony oraz metadanych załączników (obrazy tylko do RAM-u przez `DownloadAttachmentToMemoryAsync`).
- **`ConfluenceHtmlConverter`**:
  - Parsowanie XHTML przez `AngleSharp`, usuwanie makr nawigacyjnych (`toc`, `children`, `pagetree`, `recently-updated`), obsługa linków >L2, konwersja do czystego Markdowna przez `ReverseMarkdown`.
- **`WikiMarkupConverter : IWikiMarkupConverter`**:
  - Konwersja Markdown -> Jira Wiki Markup (API v2): nagłówki (`#` -> `h1.`..`h6.`), pogrubienie (`**x**` -> `*x*`), kursywa (`*x*` -> `_x_`), kod inline (`` `x` `` -> `{{x}}`), bloki kodu (` ```lang ` -> `{code:lang}...{code}`), listy punktowane i numerowane (`*`, `#`), linki (`[text](url)` -> `[text|url]`), tabele (`||header||` / `|cell|`), cytaty (`{quote}`).

### 3.3. `pii-engine` (`src/JiraConnector.Cli/PiiEngine/**`)
- **`MetadataPseudonymizer` (Warstwa 1):**
  - Deterministyczne mapowanie nazw/identyfikatorów autorów (`Reporter`, `Comment.Author`, `Page.Author`) na `[Użytkownik_1]`, `[Użytkownik_2]`, ... spójne w całej paczce. Mapa istnieje wyłącznie w RAM-ie podczas jednego uruchomienia i nigdy nie jest zapisywana na dysk.
- **`DeterministicRedactor` (Warstwa 2):**
  - Kompilowane `[GeneratedRegex]` + walidacja sum kontrolnych:
    - `PESEL` (11 cyfr + wagi `1,3,7,9,1,3,7,9,1,3` + kontrola daty) -> `[PESEL]`
    - `NIP` (10 cyfr, opcjonalne myślniki/spacje + wagi `6,5,7,2,3,4,5,6,7` mod 11 != 10) -> `[NIP]`
    - `REGON` (9 lub 14 cyfr + suma kontrolna) -> `[REGON]`
    - `IBAN` / `NRB` (PL + 26 cyfr lub 26 cyfr z opcjonalnymi spacjami + mod 97 == 1) -> `[IBAN]`
    - `PL_ID_CARD` (numer dowodu osobistego: 3 litery + 6 cyfr + suma kontrolna wagami `7,3,1,9,7,3,1,7,3`) -> `[DOWOD_OSOBISTY]`
    - `PHONE` (polskie i międzynarodowe formaty telefonów) -> `[TELEFON]`
    - `EMAIL` (adresy e-mail) -> `[EMAIL]`
  - **Zasada krytyczna:** `allowlist.yaml` **NIGDY** nie wyłącza Warstwy 2.
- **`AllowlistLoader`:**
  - Wczytuje `allowlist.yaml` przez `YamlDotNet`, kompiluje dopasowania `exact` (case-insensitive) oraz `regex` (obsługa polskiej fleksji).
- **`PresidioClient : IPresidioClient` & `AnonymizerPipeline : IAnonymizerPipeline` (Warstwa 3 + Obrazy):**
  - Wywołanie lokalnego `127.0.0.1:5002/analyze` z `language: pl`, `score_threshold` (domyślnie `0.65`), `entities: ["PERSON", "LOCATION", "NRP", "PL_PESEL"]`.
  - Filtrowanie dopasowań przez `allowlist.yaml` (wyłącznie dla Warstwy 3).
  - Rozwiązywanie nakładających się zakresów (wyższy `score` wygrywa; przy remisie dłuższy zakres) i lokalna podmiana od końca tekstu (malejąco po `Start`) na tagi `[PERSON]`, `[LOCATION]`, `[NRP]`, `[PESEL]`.
  - Obrazy: dla każdego załącznika o rozszerzeniu z `SupportedImageExtensions` pobranie do `byte[]` w RAM-ie -> wysłanie do `127.0.0.1:5003/redact` -> zapis w `ExportBundle.RedactedImages` jako `<nazwa>_REDACTED.<ext>`. Załączniki nieobrazkowe (`.pdf`, `.xlsx`, `.docx`, `.csv`, `.log` itd.) nie są pobierane — w Markdownie dodawany jest placeholder `[Pominięto załącznik: <nazwa> — sprawdź ręcznie]`.

### 3.4. `exporter-cli` (`src/JiraConnector.Cli/Export/**` + `Program.cs`)
- **Struktura wyjściowa `output/YYYY-MM-DD/`:**
  ```text
  output/YYYY-MM-DD/
  ├── _redaction_report.md                 # Wyłącznie statystyki zbiorcze (ZERO surowego PII)
  ├── _quarantine_images/
  │   ├── Jira/<KEY>/<plik>_REDACTED.png
  │   └── Confluence/<ID>_<Slug>/<plik>_REDACTED.png
  ├── ready_for_claude/
  │   ├── _index.md                        # Spis zadań, powiązań Confluence L1/L2, linki relatywne
  │   ├── Jira/<KEY>/
  │   │   ├── <KEY>_task.md                # YAML frontmatter + opis + AC + lista załączników
  │   │   ├── <KEY>_comments.md
  │   │   └── images/                      # Docelowe miejsce po komendzie `approve`
  │   └── Confluence/<ID>_<Slug>/
  │       ├── CONF-<ID>_page.md            # YAML frontmatter + treść MD
  │       ├── CONF-<ID>_comments.md
  │       └── images/                      # Docelowe miejsce po komendzie `approve`
  └── published/                           # Archiwum opublikowanych plików po `publish`
  ```
- **Komendy CLI (`System.CommandLine`):**
  - `fetch [--jql <query>] [--output <dir>] [--date <YYYY-MM-DD>]`: pobiera Jira + Confluence L1/L2, anonimizuje tekst i obrazy w RAM-ie, zapisuje paczkę wyjściową.
  - `approve [--date <YYYY-MM-DD>] [--output <dir>] [--all | --file <relativePath>]`: przenosi zweryfikowane przez człowieka obrazy z `_quarantine_images/` do `ready_for_claude/.../images/` i aktualizuje referencje obrazów w plikach `.md`.
  - `publish --input <file|dir> [--dry-run] [--as-comment] [--date <YYYY-MM-DD>] [--output <dir>]`:
    1. Skanuje pliki przez `PlaceholderScanner` (blokuje publikację, jeśli wykryje nieusunięte placeholdery typu `[PESEL]`, `[NIP]`, `[REGON]`, `[IBAN]`, `[DOWOD_OSOBISTY]`, `[TELEFON]`, `[EMAIL]`, `[PERSON]`, `[LOCATION]`, `[NRP]`, `[Użytkownik_*]`, `[Pominięto załącznik:*]`, `[Link poza zakresem eksportu*]`).
    2. Konwertuje Markdown -> Jira Wiki Markup przez `IWikiMarkupConverter`.
    3. Dla `--dry-run`: wypisuje podgląd Wiki Markup bez wywołania Jira API.
    4. Bez `--dry-run`: wysyła aktualizację do Jiry i archiwizuje opublikowany plik w `output/YYYY-MM-DD/published/`.

---

## 4. Wymagane testy jednostkowe (`xUnit`)

Zgodnie z `docs/AGENTS.md` projekt `tests/JiraConnector.Tests` musi pokrywać:
1. **Warstwa 2 (`DeterministicRedactorTests`):**
   - Poprawny i błędny PESEL (walidacja sumy kontrolnej — błędna suma NIE może być fałszywie maskowana lub testy weryfikują rozróżnienie).
   - Poprawny i błędny NIP (z myślnikami i bez).
   - REGON (9 i 14 cyfr).
   - IBAN / NRB (PL, mod-97).
   - Numer dowodu osobistego (3 litery + 6 cyfr + suma kontrolna).
   - Numery telefonów (różne formaty PL/+48).
   - Adresy e-mail.
2. **Allowlist & polska fleksja (`AllowlistTests`, `AnonymizerPipelineTests`):**
   - Dopasowanie exact (case-insensitive) oraz regex dla polskiej odmiany (np. `ePUAP-ie`, `KSeF-u`, `Rejestrowi`).
   - **Krytyczny test bezpieczeństwa:** wpis w `allowlist.yaml` pasujący do PESEL/NIP/e-mail/telefonu **NIGDY** nie wyłącza Warstwy 2.
   - Rozwiązywanie nakładających się encji Presidio (wyższy `score` wygrywa) i podmiana od końca tekstu.
3. **Confluence L1/L2 (`ConfluenceDeduplicationTests`):**
   - Deduplikacja współdzielonego `pageId` między wieloma zadaniami Jira.
   - Ochrona przed cyklami (L1 -> L2 -> L1).
   - Egzekwowanie `MaxL2PagesPerL1` oraz `AllowedSpaces`.
   - Zamiana linków >L2 na `[Link poza zakresem eksportu (poziom >2): <Tytuł>]` i usuwanie makra `toc`.
4. **Konwerter Wiki Markup (`WikiMarkupConverterTests`):**
   - Nagłówki, pogrubienie, kursywa, kod inline, bloki kodu z językiem, listy, linki, tabele, cytaty.
5. **Blokada placeholderów w `publish` (`PlaceholderScannerTests`):**
   - Wykrywanie wszystkich typów placeholderów i blokada publikacji (zwrócenie naruszeń z numerem linii).
   - Przepuszczenie czystego, zrefinowanego Markdowna bez placeholderów.
6. **Audyt bezpieczeństwa i raportowania (`MarkdownExporterTests`, `SecurityAuditTests`):**
   - Weryfikacja, że `_redaction_report.md` nie zawiera żadnych surowych wartości PII.
   - Weryfikacja braku sekretów w `appsettings.json` oraz bindowania portów Docker wyłącznie na `127.0.0.1`.

---

## 5. Wykaz paczek NuGet i licencji (Zero GPL/AGPL)

| Projekt | Pakiet NuGet | Wersja | Licencja | Zastosowanie |
| :--- | :--- | :--- | :---: | :--- |
| `JiraConnector.Cli` | `Microsoft.Extensions.Configuration` | `10.0.0` | **MIT** | Konfiguracja |
| `JiraConnector.Cli` | `Microsoft.Extensions.Configuration.Json` | `10.0.0` | **MIT** | `appsettings.json` |
| `JiraConnector.Cli` | `Microsoft.Extensions.Configuration.EnvironmentVariables` | `10.0.0` | **MIT** | Zmienne środowiskowe |
| `JiraConnector.Cli` | `Microsoft.Extensions.Configuration.UserSecrets` | `10.0.0` | **MIT** | `dotnet user-secrets` |
| `JiraConnector.Cli` | `Microsoft.Extensions.DependencyInjection` | `10.0.0` | **MIT** | Kontener DI |
| `JiraConnector.Cli` | `Microsoft.Extensions.Http` | `10.0.0` | **MIT** | `IHttpClientFactory` |
| `JiraConnector.Cli` | `Microsoft.Extensions.Logging` | `10.0.0` | **MIT** | Logowanie |
| `JiraConnector.Cli` | `Microsoft.Extensions.Logging.Console` | `10.0.0` | **MIT** | Logger konsolowy |
| `JiraConnector.Cli` | `Microsoft.Extensions.Options.ConfigurationExtensions` | `10.0.0` | **MIT** | Bindowanie `IOptions<T>` |
| `JiraConnector.Cli` | `System.CommandLine` | `2.0.0-beta4.22272.1` | **MIT** | Parser komend CLI |
| `JiraConnector.Cli` | `AngleSharp` | `1.11.4` | **MIT** | Parser XHTML Confluence |
| `JiraConnector.Cli` | `ReverseMarkdown` | `4.6.0` | **MIT** | Konwersja HTML -> Markdown |
| `JiraConnector.Cli` | `YamlDotNet` | `18.1.2` | **MIT** | `allowlist.yaml` i YAML frontmatter |
| `JiraConnector.Tests` | `Microsoft.NET.Test.Sdk` | `17.11.1` | **MIT** | Host testów |
| `JiraConnector.Tests` | `xunit` | `2.9.2` | **Apache-2.0** | Framework testowy |
| `JiraConnector.Tests` | `xunit.runner.visualstudio` | `2.8.2` | **Apache-2.0** | Runner xUnit |
| `JiraConnector.Tests` | `coverlet.collector` | `6.0.2` | **MIT** | Pokrycie testami |

*Wyjątek audytowy w kontenerze Docker (zgodny z `docs/spec.md`):* model spaCy `pl_core_news_lg` (CC BY-SA 4.0) używany wyłącznie wewnętrznie w lokalnych kontenerach Presidio.

---

## 6. Uwaga środowiskowa (.NET SDK)

Projekt targetuje natywnie **`.NET 10` (`net10.0`, C# 14)** zgodnie z lokalnie zainstalowanym środowiskiem (SDK `10.0.201`, runtime `.NET 10.0.5`).
