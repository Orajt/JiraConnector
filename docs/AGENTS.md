# AGENTS.md — Orkiestracja agentów w Antigravity

## Zasada nadrzędna
Sesję główną prowadzi **Orchestrator (Gemini Neon, effort: low)**. Orchestrator **nie pisze planu ani kodu produkcyjnego** — jego zadaniem jest wyłącznie dekompozycja, delegowanie zadań do sub-agentów, egzekwowanie przypisanych modeli/effortów oraz weryfikacja bramek jakości po każdym etapie.

## Rejestr sub-agentów i ruting modeli (ŚCISŁE WYMAGANIE)

| ID | Sub-agent | Model | Effort | Zależności | Zakres |
| :--- | :--- | :--- | :---: | :--- | :--- |
| `architect` | Architect / Planner | **Gemini Neon** | `medium` | — | `docs/PLAN.md`, solucja `.NET 8`, `Models/`, konfiguracja, `User Secrets`, `allowlist.yaml`. |
| `docker-nlp` | Docker & NLP Engineer | **Gemini Helium** | `low` | `architect` | `docker/` (`presidio-analyzer` PL, `presidio-image-redactor` PL + Tesseract, `nlp-pl.yaml`, `docker-compose.yml` na `127.0.0.1`). |
| `atlassian` | Atlassian Integrator | **Gemini Helium** | `medium` | `architect` | `JiraClient` (API v2 Cloud + DC), `ConfluenceClient` (L1/L2, deduplikacja, XHTML → MD), `WikiMarkupConverter` (MD → Jira Wiki). |
| `pii-engine` | PII & Anonymization Engineer | **Gemini Helium** | `high` | `docker-nlp`, `atlassian` | `PresidioClient`, `AnonymizerPipeline` (3 warstwy, sumy kontrolne PESEL/NIP, `allowlist.yaml` tylko dla Warstwy 3, obrazy wyłącznie w RAM-ie). |
| `exporter-cli` | Exporter & CLI Engineer | **Gemini Helium** | `medium` | `pii-engine` | `MarkdownExporter` (YAML frontmatter, ścieżki relatywne, `_index.md`, `_redaction_report.md`), kwarantanna, CLI `fetch`, `approve`, `publish` (`--dry-run`, skaner placeholderów, `published/`). |
| `code-reviewer` | Code & Architecture Reviewer | **Gemini Neon** | `medium` | `exporter-cli` | Przegląd całości kodu pod kątem zgodności z `SPEC.md` i `PLAN.md`, architektury, błędów logicznych i czytelności. Nie edytuje kodu — wydaje werdykt `APPROVED` lub listę zadań naprawczych. |
| `fixer` | Fixer / Refactor Engineer | **Gemini Helium** | `medium` | `code-reviewer` (gdy są uwagi) | Realizuje listę poprawek wskazaną przez `code-reviewer` i uruchamia `dotnet build`. |
| `security-qa` | Security & QA Reviewer | **Gemini Helium** | `high` | `code-reviewer` (`APPROVED`) | Audyt licencji (zero GPL), testy `xUnit`, weryfikacja twardych reguł bezpieczeństwa (RODO, brak PII w logach, obrazy w RAM-ie). |

## Protokół pracy Orchestratora
1. **Plan:** Uruchom `architect` (Neon / medium) w celu wygenerowania `docs/PLAN.md` i szkieletu solucji.
2. **Checkpoint #1 (akceptacja człowieka):** Przedstaw użytkownikowi zwięzłe podsumowanie `docs/PLAN.md` i poczekaj na potwierdzenie przed startem implementacji.
3. **Równoległość:** Po akceptacji planu uruchom `docker-nlp` oraz `atlassian` równolegle.
4. **Sekwencja implementacyjna:** Po zaliczeniu obu uruchom kolejno `pii-engine` → `exporter-cli`.
5. **Bramka Code Review i pętla poprawek:**
   - Po `exporter-cli` uruchom `code-reviewer` (**Gemini Neon, effort: medium**).
   - Jeśli `code-reviewer` zgłosi uwagi, przekaż listę poprawek do `fixer` (**Gemini Helium, effort: medium**), a po wdrożeniu poprawek ponownie wywołaj `code-reviewer` (maksymalnie 2 iteracje; przy dalszym braku `APPROVED` eskaluj do użytkownika).
6. **Bramka końcowa Security & QA:** Dopiero po uzyskaniu `APPROVED` od `code-reviewer` uruchom `security-qa` (**Gemini Helium, effort: high**). Jeśli `security-qa` wykryje błędy lub luki, odeślij je do `fixer` (Helium / medium) lub właściwego sub-agenta (maks. 2 próby).
7. **Przekazywanie kontekstu:** Każdemu sub-agentowi przekazuj wyłącznie `docs/SPEC.md`, przypisaną mu sekcję z `docs/PLAN.md` oraz listę plików w jego zakresie.

## Twarde reguły inżynierskie (weryfikowane przez `security-qa`)
- **Zero wycieku PII w logach i raportach:** Nigdy nie loguj surowych wyciętych wartości ani w konsoli, ani w `_redaction_report.md`.
- **Zero surowych obrazów na dysku:** Obrazy pobrane z Jiry/Confluence przetwarzaj wyłącznie w RAM-ie (`byte[]` / `MemoryStream`) do czasu otrzymania wersji po OCR z `presidio-image-redactor`.
- **Licencje:** Dozwolone wyłącznie MIT, Apache-2.0, BSD-3-Clause (wyjątek wewnętrzny w kontenerze: model `pl_core_news_lg` CC BY-SA 4.0).
- **Testy obowiązkowe (`xUnit`):** Każda reguła z Warstwy 2 (PESEL, NIP, IBAN, dowód, telefon, e-mail), polska odmiana w `allowlist.yaml`, deduplikacja Confluence L1/L2, blokada placeholderów w `publish` oraz konwerter Wiki Markup.