# ramready

[English](README.md) · **正體中文**

避免 AI 程式代理把 Windows 的 RAM 用滿。代理在執行吃記憶體的工作前先呼叫 `ramready prepare`；太滿時會回收一次，再告訴代理能不能開始。

```text
> ramready prepare
可以執行：回收後使用率低於 80%
```

- **為代理設計：** 一個指令，用結束代碼明確回答能不能執行，需要時有 JSON；不會跳出詢問，也不必等人核准系統管理員權限。
- **可以放心交給它：** 不關閉任何程式，不讀寫其他程式的記憶體內容，也不會留下背景程式。
- **單純獨立：** 只使用 Windows 正式公開的 API，沒有驅動程式、網路連線或遙測，可從 WSL 呼叫。

一般人也能用：單獨執行 `ramready` 會立即全面回收。在 64 GB 電腦上的一次實測中，當時有遊戲占著 38 GiB，使用率從 95% 降到 38%。實際效果取決於正在執行的程式，見[可以期待什麼](#可以期待什麼)。

> 早期版本（0.x），只在 Windows 11 x64 測試過。

| 環境 | 支援 |
|---|---|
| Windows 11 x64 | 支援 |
| WSL | 支援，呼叫 `ramready.exe`。量測與回收的都是 Windows 這一側；WSL 內部的記憶體交給 WSL 自己的 [`autoMemoryReclaim`](https://learn.microsoft.com/en-us/windows/wsl/wsl-config) |
| macOS、原生 Linux | 不支援，回收依賴 Windows 的功能 |

## 安裝

從 [Releases](https://github.com/kuangltw/ramready/releases) 下載 zip，解壓縮後把該資料夾加入使用者的 `PATH`，代理才找得到 `ramready`。不需要另外安裝其他東西。

檔案沒有程式碼簽章，Windows 可能會顯示「不明發行者」警告。每個版本都由 GitHub Actions 從標籤對應的原始碼編譯，可以自行驗證：

```powershell
gh attestation verify ramready-0.1.0-win-x64.zip --repo kuangltw/ramready
```

## 給 AI 代理

有兩種做法，建議用 Hook：由程式檢查，平常不佔用代理的上下文，有事才出現訊息。我們自己使用時，只安裝 Skill 的代理看得到它，卻從來沒有使用。

### 用 Hook 強制（Claude Code、Codex）

每次測試或建置前由程式檢查，不必在 `AGENTS.md` 或 `CLAUDE.md` 加規則。

> **請先用 `ramready --version` 確認是 0.2.0 以上。** 舊版不認得 `hook`，會回傳 2，代理的所有 shell 指令都會被擋下。

Claude Code 加到 `~/.claude/settings.json`；Codex 加到 `~/.codex/hooks.json`，並用 `/hooks` 信任一次。在 WSL 內請用 `ramready.exe hook`。

```json
{
  "hooks": {
    "PreToolUse": [
      { "matcher": "Bash|PowerShell", "hooks": [{ "type": "command", "command": "ramready hook", "timeout": 30 }] }
    ]
  }
}
```

要多嚴格由您決定，用[設定](#設定)的 `hookMode` 選擇：

| `hookMode` | 使用率達到門檻時 |
|---|---|
| `enforce`（預設） | 擋下指令，要求代理執行 `ramready prepare` 或等待 |
| `remind` | 照常執行，只提醒代理 |
| `off` | 完全不檢查 |

- 認得常見的測試與建置指令，例如 `dotnet test`、`npm run build`、`pytest`、`cargo test`、`gradle build`、`docker compose up`。自己的腳本可用 `hookCommands` 加入。
- 其他指令直接放行，不檢查記憶體。
- 這是資源檢查，不是安全機制：依指令文字判斷，Hook 本身出錯時指令會照常執行。
- Hook 不會自己回收記憶體。
- 已用 Claude Code 實測；Codex 依官方文件設定，格式相同，若無法使用請開 issue。

### 用文字說明（任何代理）

把下面這段貼進 `AGENTS.md` 或 `CLAUDE.md`，或把 [`skills/ramready`](skills/ramready/SKILL.md) 複製到代理的 skills 資料夾：

```markdown
執行吃記憶體的工作前（完整測試、建置、模擬、本機模型、大量瀏覽器），先執行 `ramready prepare`。
在 WSL 內執行 `ramready.exe prepare`。逾時請設 2 分鐘。
- 結束代碼 0：開始工作。
- 結束代碼 3：不要開始。減少同時執行的工作，或等執行中的完成後再試；仍不行就告訴使用者哪些程式
  占用最多（輸出中有列出）。
- 結束代碼 4：不要開始。回收沒有幫助，請使用者關閉程式。
- 其他代碼：回報訊息。不要反覆重試，也不要關閉不是自己啟動的程式。
- 不要為了查看用法而執行沒有參數的 `ramready`，那會立即全面回收；請用 `ramready --help`。
```

也可以直接交給 shell 判斷：

```bash
ramready prepare && dotnet test                              # Bash、PowerShell 7
ramready prepare; if ($LASTEXITCODE -eq 0) { dotnet test }   # Windows PowerShell 5.1
```

### `prepare` 怎麼判斷

只在呼叫的當下檢查一次，由上而下以第一個符合的為準：

| 情況 | 處理 | 結束代碼 |
|---|---|---|
| 認可記憶體達上限的 95% | 不回收，因為沒有幫助 | 4 |
| 使用率低於門檻 | 不回收 | 0 |
| 別的代理 1 分鐘內剛回收過 | 最多等 60 秒看效果 | 0 或 3 |
| 10 分鐘內回收過 | 不重複，只回報 | 3 |
| 其他情況 | 回收**一次**，最多等 60 秒再檢查 | 0 或 3 |

結束後不會留下任何背景程式，所以不會反覆觸發。它也不會保留記憶體：兩個工作同時通過檢查後，仍可能一起把 RAM 用滿。

## 其他用法

```powershell
ramready                         # 立即全面回收
ramready --exclude Code,node     # 保留指定程式
ramready --dry-run               # 只看會處理什麼
ramready prepare --max-load 60   # 只有這次改用不同門檻
ramready status --top 10         # 目前的記憶體用量
```

### 設定

可選用的設定檔 `%LOCALAPPDATA%\ramready\config.json`。`--max-load` 優先於設定檔，`--exclude` 則會加到設定檔的清單；內容有誤時會報錯，不會忽略。

```json
{
  "maxLoadPercent": 80,
  "reclaimIntervalMinutes": 10,
  "exclude": [],
  "hookMode": "enforce",
  "hookCommands": ["run-simulation.sh"]
}
```

前兩項影響 `prepare` 與 Hook，`exclude` 影響所有全面回收。`hookMode` 可填 `enforce`、`remind` 或 `off`。`hookCommands` 增加 Hook 要檢查的指令，指令包含其中任何文字就算。修改後立即生效。0.1.0 不接受這兩個 Hook 設定，換回舊版時要先移除。訊息語言可用環境變數 `RAMREADY_LANG`（`en` 或 `zh`）指定。

### 進階指令

| 指令 | 用途 |
|---|---|
| `check --min-available 16GB --min-commit-headroom 8GB` | 只判斷夠不夠，不做任何變更 |
| `record --duration 300 --out run.jsonl --process game` | 每秒記錄一次到檔案 |
| `reclaim --all`／`reclaim --process <PID 或名稱>` | 預覽；加 `--execute` 才回收，`--observe 60` 可觀察後續變化（期間其他程式的變化也會計入） |

任何指令都能加 `--json`；全面回收時加 `--details` 會列出每個程序。

## 可以期待什麼

回收是把程式的頁面移出「工作集」。還在用的頁面一碰到就會搬回來；一陣子沒用的會留在外面，那就是省下的記憶體。

- 程式占著大量沒在用的記憶體時最有效，例如遊戲先前載入的檔案。
- 記憶體都在使用中時效果很小。一次實測中，正在使用的開發工具 5 分鐘內搬回約 87%。
- **無法修復記憶體洩漏**，也不會減少認可記憶體，只有關閉程式才行。
- 程式可能短暫卡頓，請先存檔。同類工具有[一則回報](https://github.com/IgorMundstein/WinMemoryCleaner/issues/131)指出清理時點選程式會當掉；我們沒有遇到，但目前只在一台電腦測過幾次。
- 不清除檔案快取，因為 Windows 本來就把它算成可用。

系統核心程序、Windows Defender、WSL 虛擬機與 Memory Compression 一律不碰。系統服務與以系統管理員執行的程式會略過，除非以系統管理員執行 `ramready`。

部分線上遊戲對第三方工具有嚴格規定，請先確認，或用 `--exclude` 排除。

## 結束代碼

| 代碼 | 意思 |
|---|---|
| 0 | 成功，或可以執行 |
| 2 | 參數或設定有誤 |
| 3 | 可用記憶體不足 |
| 4 | 認可記憶體不足：應關閉程式，不要回收 |
| 5 | 權限不足 |
| 6 | 找不到程序，或名稱不唯一 |
| 7 | 程序受保護 |
| 8 | 剛回收過，或另一個回收正在執行 |
| 9 | 逾時或取消 |
| 10 | 不支援 |
| 11 | 部分完成 |
| 20 | 內部錯誤 |

`ramready hook` 例外，只會回傳 0，出錯時回傳 1，因為代理工具把 2 當成「擋下」。

自動化請依結束代碼與 JSON 的 `code`、`reason`、`result` 判斷，不要比對訊息文字。版本 1 的格式只會增加欄位；大小以位元組表示；不適用的外層欄位會省略，讀不到的值為 `null`。

## 建置

需要 [`global.json`](global.json) 指定的 .NET SDK 版本，讓每次建置都使用相同的套件。

```powershell
dotnet build
dotnet test
```

參與開發請見 [CONTRIBUTING.md](CONTRIBUTING.md)。採用 [MIT](LICENSE) 授權。
