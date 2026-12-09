# Instalacja (Tekla 2022) — wersja rozszerzona

Rozszerzona wersja serwera [tempalg1n/tekla-mcp-server](https://github.com/tempalg1n/tekla-mcp-server)
v0.9.1: 153 narzędzia MCP, 8 promptów, log wywołań, lokalne wyszukiwanie semantyczne (RAG).
Budowana i testowana na **Tekla Structures 2022** (.NET Framework 4.8). Pełny opis po angielsku:
[README](../README.md#install-this-fork-tekla-2022-from-source).

## Wymagania

- Windows 10/11, Tekla Structures 2022 (domyślnie `C:\TeklaStructures\2022.0`)
- .NET Framework 4.8 (jest w Windows), [.NET SDK 8 lub 9](https://dotnet.microsoft.com/download) — tylko do budowania
- Git, klient MCP (np. Claude Desktop)

## Kroki

1. Pobranie kodu:
   ```powershell
   git clone https://github.com/DRAFTCON-PL/tekla-mcp-server-ext.git
   cd tekla-mcp-server-ext
   ```
2. Budowanie z DLL Tekli 2022:
   ```powershell
   dotnet build TeklaMcp.sln -c Release `
     -p:TeklaBinDir="C:\TeklaStructures\2022.0\bin" -p:TeklaVersion=2022.0.10715
   ```
3. Skopiować cały folder `src\TeklaMcp.Server\bin\Release\net48\` np. do `C:\Tools\TeklaMcp-tekla2022\`.
4. (Opcjonalnie) model semantyczny: pobrać `onnx/model_quantized.onnx` i `tokenizer.json` z
   [Xenova/multilingual-e5-small](https://huggingface.co/Xenova/multilingual-e5-small) do
   `%LOCALAPPDATA%\TeklaMcp\models\multilingual-e5-small\`. Bez modelu działa wyszukiwanie słownikowe (BM25).
5. Wpis w `%APPDATA%\Claude\claude_desktop_config.json` (najpierw kopia pliku):
   ```json
   {
     "mcpServers": {
       "tekla2022": {
         "command": "C:\\Tools\\TeklaMcp-tekla2022\\TeklaMcp.Server.exe",
         "env": {
           "TEKLA_BIN_DIR": "C:\\TeklaStructures\\2022.0\\bin",
           "TEKLA_MCP_SEMANTIC": "1",
           "TEKLA_MCP_CALL_LOG": "1",
           "TEKLA_MCP_READ_ONLY": "0"
         }
       }
     }
   }
   ```
   - `TEKLA_MCP_READ_ONLY=1` — tylko 64 narzędzia odczytu (zalecane na start na realnym projekcie).
   - `TEKLA_MCP_CALL_LOG=1` — log wywołań w `%LOCALAPPDATA%\TeklaMcp\logs\calls.jsonl`.
6. Pełny restart klienta (ikona w zasobniku → Quit, ponowne uruchomienie).
7. Weryfikacja: otworzyć model w Tekli 2022, poprosić asystenta o `tekla_get_connection_info`
   → `connected: true`, nazwa modelu, brak `assemblyLoadProblems`; 153 narzędzia (64 w trybie read-only).

Aktualizacja: `git pull`, budowanie, zamknięcie klienta, nadpisanie folderu `net48`, uruchomienie klienta
(działający serwer blokuje swoje DLL).

## Bezpieczeństwo

Zmiany w modelu domyślnie idą jako podgląd (`apply=false`); zapis dopiero po `apply=true`.
Obiekty utworzone/zmienione mają UDA `MCP_ORIGIN`; Ctrl+Z w Tekli cofa zmiany.

## Źródła i licencje

Baza: tempalg1n/tekla-mcp-server (MIT). Rozszerzenia napisane od zera; z innych projektów
(martin9020, teknovizier — GPL-3.0, osc-bouw, Sam-AEC, pawellisowski) wzięto tylko pomysły, bez kodu.
Szczegóły: [README → Credits](../README.md#credits-and-license). Model e5: MIT, nie jest dołączony.
