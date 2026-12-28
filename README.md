# Offline Jira & Confluence Refinement Sanitizer (`JiraConnector`)

Lokalna aplikacja CLI w **.NET 10 (C# 14)** przeznaczona do bezpiecznego przygotowywania zadań Jira oraz powiązanych stron Confluence do sesji refinementu (np. z wykorzystaniem asystenta AI) w środowiskach o rygorystycznych wymogach **RODO** (m.in. sektor finansów publicznych).

Cała warstwa anonimizacji tekstu i obrazów działa w **100% offline** na lokalnym komputerze (zero zewnętrznych wywołań AI/NLP).

---

## 1. Architektura

```text
Jira (REST API v2: Cloud / Data Center) + Confluence (L1/L2)
                          │
                          ▼
            ┌───────────────────────────────┐
            │   JiraConnector.Cli (.NET 10) │
            │                               │
            │  1. Warstwa 1: Pseudonimizacja│  [Użytkownik_1], [Użytkownik_2]...
            │  2. Warstwa 2: Regex+checksum │  PESEL, NIP, REGON, IBAN, dowód, tel, e-mail
            │  3. Warstwa 3: Presidio NLP   │──► Docker 127.0.0.1:5002 (presidio-analyzer PL)
            │  4. Obrazy (RAM-only OCR)     │──► Docker 127.0.0.1:5003 (Tesseract pol+eng + Dark Mode)
            │  5. Biurowe / CSV (RAM scan)  │──► _quarantine_attachments/ + sugestie w raporcie
            └───────────────┬───────────────┘
                            ▼
            output/YYYY-MM-DD/
            ├── _redaction_report.md        (wyłącznie statystyki — zero PII)
            ├── _quarantine_images/         (zredagowane PNG przed `approve`)
            ├── _quarantine_attachments/    (oryginały .xlsx/.xls/.docx/.doc/.csv + ocena PII)
            ├── ready_for_claude/           (Markdown gotowy do refinementu)
            └── published/                  (archiwum po `publish`)
```

### Lokalne kontenery Docker (`docker/docker-compose.yml`)
- **`presidio-analyzer` (`127.0.0.1:5002`)** — silnik NER dla języka polskiego oparty o `spaCy` (`pl_core_news_lg`), wykrywający m.in. `PERSON` i `LOCATION`.
- **`presidio-image-redactor` (`127.0.0.1:5003`)** — lekki serwis OCR (`tesseract-ocr` z pakietami `pol+eng`), automatyczną inwersją zrzutów w **Dark Mode** oraz drugim przebiegiem `eng` poprawiającym rozpoznawanie znaków `@` w adresach e-mail. Zwraca koordynaty słów i zamazuje obszary PII z konfigurowalnym marginesem (`OcrPaddingPx`).

---

## 2. Bezpieczeństwo i zgodność RODO

- **100% offline w przetwarzaniu PII:** brak jakichkolwiek zapytań do zewnętrznych API AI/NLP.
- **Sieć lokalna wyłącznie na loopback:** kontenery Docker są zbindowane wyłącznie na `127.0.0.1:5002` i `127.0.0.1:5003`.
- **Zero sekretów w repozytorium:** tokeny i hasła przechowywane są wyłącznie w `dotnet user-secrets` (`UserSecretsId: e7b4a9d2-6c31-4f8a-9b1e-2d5c8a7f4e10`) lub w zmiennych środowiskowych z prefiksem `JIRACONNECTOR_`.
- **3 warstwy anonimizacji + RAM-only OCR:**
  1. **Warstwa 1 (Metadane):** spójna pseudonimizacja autorów i komentujących (`[Użytkownik_1]`, `[Użytkownik_2]`, ...) w obrębie jednej paczki.
  2. **Warstwa 2 (Deterministyczna):** skompilowane `[GeneratedRegex]` + weryfikacja sum kontrolnych dla **PESEL**, **NIP**, **REGON**, **IBAN/NRB (PL)**, **numeru dowodu osobistego**, **numerów telefonów** oraz **adresów e-mail**.
  3. **Warstwa 3 (Presidio NLP):** statystyczna detekcja `PERSON` i `LOCATION` w języku polskim, z lokalnym rozwiązywaniem nakładających się zakresów (wyższy `score` wygrywa) i podmianą od końca tekstu.
  4. **Obrazy w pamięci RAM:** załączniki `.png`, `.jpg`, `.jpeg`, `.webp` pobierane są wyłącznie do `byte[]` w RAM-ie; na dysk trafia dopiero wersja po zamazaniu (`_REDACTED.png`) w `_quarantine_images/`.
- **Twarda zasada `allowlist.yaml`:** biała lista dotyczy **wyłącznie Warstwy 3** i **nigdy** nie wyłącza Warstwy 2 ani Warstwy 1.
- **Zero surowego PII w logach i raportach:** konsola oraz `_redaction_report.md` zawierają wyłącznie statystyki zagregowane (warstwa, typ encji, identyfikator dokumentu, pole) — nigdy wycięte dane osobowe.
- **Licencje (audyt korporacyjny):** wyłącznie **MIT**, **Apache-2.0** i **BSD-3-Clause** (zero GPL/AGPL w kodzie i zależnościach NuGet). Wyjątek audytowy: model językowy `pl_core_news_lg` (CC BY-SA 4.0) używany wyłącznie wewnętrznie w lokalnym kontenerze Docker.

---

## 3. Wymagania

- **.NET 10 SDK** (`dotnet --version` >= `10.0.x`)
- **Docker** lub **Rancher Desktop** (z włączonym `docker compose`)

---

## 4. Szybki start (krok po kroku)

### Krok 1: Uruchomienie lokalnych kontenerów NLP i OCR

```bash
docker compose -f docker/docker-compose.yml up -d --build
```

Sprawdź gotowość obu serwisów (oba powinny zwrócić HTTP `200 OK`):

```bash
curl -fsS http://127.0.0.1:5002/health
curl -fsS http://127.0.0.1:5003/health
```

### Krok 2: Konfiguracja sekretów (`dotnet user-secrets` lub zmienne środowiskowe)

#### Tryb Jira / Confluence Cloud (Basic Auth: e-mail + API Token)
```bash
dotnet user-secrets --project src/JiraConnector.Cli set "Jira:BaseUrl" "https://twoja-organizacja.atlassian.net"
dotnet user-secrets --project src/JiraConnector.Cli set "Jira:AuthMode" "Cloud"
dotnet user-secrets --project src/JiraConnector.Cli set "Jira:Email" "twoj.email@example.com"
dotnet user-secrets --project src/JiraConnector.Cli set "Jira:ApiToken" "<TWOJ_JIRA_API_TOKEN>"

dotnet user-secrets --project src/JiraConnector.Cli set "Confluence:BaseUrl" "https://twoja-organizacja.atlassian.net/wiki"
dotnet user-secrets --project src/JiraConnector.Cli set "Confluence:AuthMode" "Cloud"
# Opcjonalnie (jeśli Confluence używa innych poświadczeń niż Jira):
dotnet user-secrets --project src/JiraConnector.Cli set "Confluence:Email" "twoj.email@example.com"
dotnet user-secrets --project src/JiraConnector.Cli set "Confluence:ApiToken" "<TWOJ_CONFLUENCE_API_TOKEN>"
```

#### Tryb Jira / Confluence Data Center (Personal Access Token — Bearer PAT)
```bash
dotnet user-secrets --project src/JiraConnector.Cli set "Jira:BaseUrl" "https://jira.internal.example.gov.pl"
dotnet user-secrets --project src/JiraConnector.Cli set "Jira:AuthMode" "DataCenter"
dotnet user-secrets --project src/JiraConnector.Cli set "Jira:PersonalAccessToken" "<TWOJ_JIRA_PAT>"

dotnet user-secrets --project src/JiraConnector.Cli set "Confluence:BaseUrl" "https://confluence.internal.example.gov.pl"
dotnet user-secrets --project src/JiraConnector.Cli set "Confluence:AuthMode" "DataCenter"
dotnet user-secrets --project src/JiraConnector.Cli set "Confluence:PersonalAccessToken" "<TWOJ_CONFLUENCE_PAT>"
```

#### Alternatywnie: zmienne środowiskowe (`JIRACONNECTOR_*`)
Każde ustawienie można podać zmienną środowiskową z prefiksem `JIRACONNECTOR_` i podwójnym podkreśleniem `__` zamiast dwukropka:

```bash
export JIRACONNECTOR_Jira__BaseUrl="https://twoja-organizacja.atlassian.net"
export JIRACONNECTOR_Jira__AuthMode="Cloud"
export JIRACONNECTOR_Jira__Email="twoj.email@example.com"
export JIRACONNECTOR_Jira__ApiToken="<TWOJ_API_TOKEN>"
export JIRACONNECTOR_Confluence__BaseUrl="https://twoja-organizacja.atlassian.net/wiki"
```

### Krok 3: Konfiguracja `src/JiraConnector.Cli/appsettings.json`

Plik `appsettings.json` **nie zawiera żadnych sekretów** i definiuje domyślne parametry działania:

```json
{
  "Jira": {
    "BaseUrl": "",
    "AuthMode": "Cloud",
    "DefaultJql": "status IN (\"ToRefinement\", \"To Do\", \"Do zrobienia\")",
    "AcceptanceCriteriaFieldId": "",
    "MaxResultsPerPage": 50
  },
  "Confluence": {
    "BaseUrl": "",
    "AuthMode": "Cloud",
    "MaxL2PagesPerL1": 5,
    "AllowedSpaces": []
  },
  "Presidio": {
    "AnalyzerBaseUrl": "http://127.0.0.1:5002",
    "ImageRedactorBaseUrl": "http://127.0.0.1:5003",
    "Language": "pl",
    "ScoreThreshold": 0.75,
    "Entities": ["PERSON", "LOCATION"],
    "AllowlistPath": "allowlist.yaml",
    "RequestTimeoutSeconds": 60,
    "OcrPaddingPx": 3
  },
  "Export": {
    "OutputRootDirectory": "output",
    "SupportedImageExtensions": [".png", ".jpg", ".jpeg", ".webp"],
    "MaxAttachmentSizeBytes": 20971520
  }
}
```

Najważniejsze parametry:
- `Jira:DefaultJql` — domyślne zapytanie JQL (`status IN ("ToRefinement", "To Do", "Do zrobienia")`).
- `Jira:AcceptanceCriteriaFieldId` — opcjonalne ID pola niestandardowego (np. `customfield_10100`) dla kryteriów akceptacji.
- `Confluence:MaxL2PagesPerL1` — bezpiecznik ograniczający liczbę stron poziomu 2 (domyślnie `5`).
- `Confluence:AllowedSpaces` — opcjonalna biała lista kluczy przestrzeni Confluence (pusta tablica = wszystkie przestrzenie).
- `Presidio:ScoreThreshold` (`0.75`), `Entities` (`["PERSON", "LOCATION"]`), `OcrPaddingPx` (`3`).

### Krok 4: Dostosowanie `allowlist.yaml`

Plik `allowlist.yaml` (w katalogu głównym repozytorium) redukuje fałszywe alarmy modelu NER w **Warstwie 3**:
- `exact` — dopasowanie dokładne (case-insensitive), np. `Jira`, `Confluence`, `KSeF`, `NBP`, `Elixir`, `ePUAP`, `ZUS`, `BIP`, `Wnioskodawca`.
- `regex` — wzorce obsługujące polską odmianę i pełne frazy kontekstowe, np.:
  - `Urząd Skarbowy w ...` (`(?i)\bUrz[ąę]d\w*\s+Skarbow\w*(?:\s+w\s+[A-ZĄĆĘŁŃÓŚŹŻ][a-ząćęłńóśźż]+)?\b`)
  - `Ministerstwo Finansów` (`(?i)\bMinisterstw\w*\s+Finans\w*\b`)
  - fleksja systemów: `ePUAP-ie`, `KSeF-u`, `Elixirze`, `Rejestrowi`, `Budżecie`, `Płatnika`.

> **Uwaga RODO:** `allowlist.yaml` nigdy nie wyłącza Warstwy 2 (PESEL, NIP, REGON, IBAN, dowód osobisty, telefon, e-mail).

---

## 5. Codzienny workflow

### 1) `fetch` — pobranie, anonimizacja i eksport paczki

Dostępne flagi:
- `--jql <zapytanie>` — nadpisuje domyślny JQL z `appsettings.json`
- `--date <YYYY-MM-DD>` — data katalogu wyjściowego (domyślnie dzisiejsza data UTC)
- `--output-dir <ścieżka>` (alias `--output`) — nadpisuje katalog wyjściowy (`output`)
- `--allowlist <ścieżka>` — nadpisuje ścieżkę do pliku `allowlist.yaml`

Przykłady:
```bash
# Pobranie z domyślnym JQL: status IN ("ToRefinement", "To Do", "Do zrobienia")
dotnet run --project src/JiraConnector.Cli -- fetch

# Pobranie dla konkretnego projektu / własnego JQL i daty
dotnet run --project src/JiraConnector.Cli -- fetch \
  --jql 'project = PROJ AND status IN ("ToRefinement", "To Do", "Do zrobienia")' \
  --date 2026-12-27 \
  --output-dir output
```

### 2) Przegląd wygenerowanej paczki `output/YYYY-MM-DD/`

```text
output/YYYY-MM-DD/
├── _redaction_report.md            # Statystyki zbiorcze (ZERO surowego PII) + sugestie dla załączników biurowych/CSV
├── _quarantine_images/             # Zredagowane PNG (_REDACTED.png) oczekujące na weryfikację wzrokową
│   ├── Jira/<KEY>/<plik>_REDACTED.png
│   └── Confluence/<ID>_<Slug>/<plik>_REDACTED.png
├── _quarantine_attachments/        # Pobrane oryginalne pliki .xlsx/.xls/.docx/.doc/.csv (bez modyfikacji pliku)
│   ├── Jira/<KEY>/<plik>.xlsx
│   └── Confluence/<ID>_<Slug>/<plik>.docx
└── ready_for_claude/               # Pliki Markdown gotowe do pracy (refinement)
    ├── _index.md                   # Spis zadań, powiązań Confluence L1/L2 i linków relatywnych
    ├── Jira/<KEY>/
    │   ├── <KEY>_task.md           # YAML frontmatter + opis + AC + lista załączników
    │   ├── <KEY>_comments.md
    │   └── images/                 # Wypełniany dopiero po komendzie `approve`
    └── Confluence/<ID>_<Slug>/
        ├── CONF-<ID>_page.md
        ├── CONF-<ID>_comments.md
        └── images/                 # Wypełniany dopiero po komendzie `approve`
```

Jak traktowane są załączniki:
- **Obrazy (`.png`, `.jpg`, `.jpeg`, `.webp`):** zamazywane w RAM-ie przez lokalny OCR i zapisywane w `_quarantine_images/` z dopiskiem `_REDACTED`. Wymagają przeglądu i zatwierdzenia komendą `approve`.
- **Pliki biurowe i CSV (`.xlsx`, `.xls`, `.docx`, `.doc`, `.csv`):** pobierane bez modyfikacji oryginalnego pliku do `_quarantine_attachments/`; ich treść jest skanowana pod kątem PII w pamięci RAM, a `_redaction_report.md` zawiera wyraźną sugestię, czy dany plik zawiera potencjalne PII i wymaga ręcznej anonimizacji przed udostępnieniem.
- **Pliki `.pdf` oraz pozostałe nieobsługiwane formaty:** pomijane bez pobierania — w Markdownie wstawiany jest placeholder `[Pominięto załącznik: <nazwa> — sprawdź ręcznie]`.

### 3) `approve` — zatwierdzenie zweryfikowanych obrazów z kwarantanny

Dostępne flagi:
- `--date <YYYY-MM-DD>` — data paczki (domyślnie dzisiaj UTC)
- `--output-dir <ścieżka>` (alias `--output`) — katalog wyjściowy
- `--all` — zatwierdza wszystkie obrazy z `_quarantine_images/`
- `--issue <KEY>` — zatwierdza obrazy wyłącznie dla wskazanego zadania Jira (np. `PROJ-123`)
- `--page <ID_Slug>` — zatwierdza obrazy dla wskazanej strony Confluence (np. `12345_architektura`)
- `--file <ścieżka_relatywna>` — zatwierdza pojedynczy plik w `_quarantine_images/`

Przykłady:
```bash
# Lista obrazów oczekujących w kwarantannie (bez flag zatwierdzających)
dotnet run --project src/JiraConnector.Cli -- approve --date 2026-12-27

# Zatwierdzenie obrazów dla jednego zadania
dotnet run --project src/JiraConnector.Cli -- approve --date 2026-12-27 --issue PROJ-123

# Zatwierdzenie wszystkich zweryfikowanych obrazów
dotnet run --project src/JiraConnector.Cli -- approve --date 2026-12-27 --all
```

Komenda przenosi zatwierdzone obrazy do `ready_for_claude/.../images/` oraz aktualizuje referencje obrazów w plikach `.md`.

### 4) `publish` — walidacja i publikacja zrefinowanego opisu do Jiry

Dostępne flagi:
- `--input <plik_lub_katalog>` — ścieżka do zrefinowanego pliku `.md` lub katalogu
- `--issue <KEY>` — publikuje folder wskazanego zadania z `ready_for_claude/Jira/<KEY>`
- `--as-comment` — publikuje jako komentarz w Jirze zamiast nadpisywać opis zadania
- `--dry-run` — uruchamia `PlaceholderScanner` i wypisuje przekonwertowany **Jira Wiki Markup** bez wysyłania żądań do Jira API
- `--date <YYYY-MM-DD>` — data paczki (domyślnie dzisiaj UTC)
- `--output-dir <ścieżka>` (alias `--output`) — katalog wyjściowy

Przykłady:
```bash
# Podgląd konwersji Markdown -> Jira Wiki Markup i kontrola placeholderów (bez zmian w Jirze)
dotnet run --project src/JiraConnector.Cli -- publish \
  --issue PROJ-123 \
  --date 2026-12-27 \
  --dry-run

# Publikacja jako komentarz w Jirze (bezpieczna opcja bez nadpisywania opisu)
dotnet run --project src/JiraConnector.Cli -- publish \
  --input output/2026-12-27/ready_for_claude/Jira/PROJ-123/PROJ-123_task.md \
  --as-comment

# Publikacja z nadpisaniem opisu i archiwizacją w output/YYYY-MM-DD/published/
dotnet run --project src/JiraConnector.Cli -- publish \
  --issue PROJ-123 \
  --date 2026-12-27
```

**Twarda blokada bezpieczeństwa (`PlaceholderScanner`):** przed wysłaniem do Jiry każdy plik jest skanowany pod kątem nieusuniętych tokenów anonimizacji (np. `[PESEL]`, `[NIP]`, `[PERSON]`, `[LOCATION]`, `[Użytkownik_1]`, `[Pominięto załącznik: ...]`, `[Link poza zakresem eksportu ...]`). Wykrycie choćby jednego placeholdera **blokuje publikację** (`[BLOCKED]`, kod wyjścia `1`) ze wskazaniem numeru linii. Po pomyślnej publikacji plik jest archiwizowany w `output/YYYY-MM-DD/published/`.

---

## 6. Testy automatyczne

Projekt zawiera ponad **200 testów jednostkowych i audytowych `xUnit`** działających w 100% offline (nie wymagają uruchomionego Dockera ani dostępu do Jiry/Confluence):

```bash
dotnet test JiraConnector.sln
```

Testy obejmują m.in.:
- wszystkie reguły Warstwy 2 z sumami kontrolnymi (PESEL, NIP, REGON, IBAN/NRB, dowód osobisty, telefon, e-mail),
- `allowlist.yaml` z polską fleksją oraz twardy test potwierdzający, że biała lista nigdy nie wyłącza Warstwy 2,
- deduplikację i ochronę przed cyklami Confluence L1/L2,
- konwerter `WikiMarkupConverter` (Markdown → Jira Wiki Markup),
- blokadę `PlaceholderScanner` w `publish`,
- audyt licencji NuGet (zero GPL/AGPL) oraz brak wycieku PII w `_redaction_report.md` i `appsettings.json`.

---

## 7. Troubleshooting

- **Polskie nazwy statusów w Jira Cloud (`"To Do"` vs `"Do zrobienia"`):**
  Jira Cloud z polskim interfejsem może zwracać lub wymagać w JQL statusu `"Do zrobienia"` zamiast `"To Do"`. Domyślny JQL obejmuje oba warianty (`status IN ("ToRefinement", "To Do", "Do zrobienia")`). Jeśli projekt używa innych nazw kolumn, podaj własny filtr przez `--jql` lub zaktualizuj `Jira:DefaultJql` w `appsettings.json`.
- **Błąd `410 Gone` w Jira Cloud (`/rest/api/2/search`):**
  Atlassian wycofuje stary endpoint `/rest/api/2/search` na rzecz `/rest/api/2/search/jql`. `JiraClient` wykrywa HTTP `410 Gone` i **automatycznie przełącza się** na `/rest/api/2/search/jql` bez dodatkowej konfiguracji.
- **Confluence Cloud API v2:**
  Upewnij się, że `Confluence:BaseUrl` w Jira Cloud zawiera ścieżkę `/wiki` (np. `https://twoja-organizacja.atlassian.net/wiki`), natomiast w Confluence Data Center wskazuje bezpośrednio na root instancji.
- **Start kontenerów w Rancher Desktop / Docker:**
  Jeśli `curl http://127.0.0.1:5002/health` zwraca `Connection refused` zaraz po `docker compose up -d`, odczekaj ok. 15–30 sekund na załadowanie modelu `pl_core_news_lg` w kontenerze `presidio-analyzer`. Postęp sprawdzisz przez:
  ```bash
  docker compose -f docker/docker-compose.yml ps
  docker compose -f docker/docker-compose.yml logs --tail=50
  ```
- **Brak sekretów (`dotnet user-secrets`):**
  Projekt ma przypisany stały identyfikator `UserSecretsId`: `e7b4a9d2-6c31-4f8a-9b1e-2d5c8a7f4e10`. Upewnij się, że wywołujesz `dotnet user-secrets` z flagą `--project src/JiraConnector.Cli`. Listę zapisanych kluczy zweryfikujesz poleceniem:
  ```bash
  dotnet user-secrets --project src/JiraConnector.Cli list
  ```
