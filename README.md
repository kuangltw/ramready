# ramready

Windows 記憶體檢查與回收工具的**原型**，給遊戲開發者與 AI 代理使用。只使用 Microsoft 正式公開的 API，不連網、不寫登錄檔、不需要系統管理員權限。

## 狀態

已實作並測試：讀取現況、資源檢查、持續記錄，以及縮減**全部程序**或**指定程序**的工作集。

全面回收已在一台 Windows 11 電腦實際執行過一次，尚未完成三次對照測試。

沒有提供：一次清空全系統工作集的 Native API、檔案快取、待命清單、已修改頁面的回收，以及 GUI、常駐與自動回收。

## 使用

```powershell
ramready                         # 立即全面回收，不看使用率
ramready --exclude Code,node     # 立即全面回收，保留指定程式
ramready prepare                 # 跑測試前用：太滿才回收一次，並回報能不能執行
ramready status --top 10         # 看現況
ramready check --min-available 16GB --min-commit-headroom 8GB
ramready record --duration 300 --out run1.jsonl --process PathOfExile
ramready reclaim --all           # 進階：只預覽，加 --execute 才執行
ramready reclaim --process <PID> --execute
```

建置：`dotnet build -c Release`，執行檔在 `src/RamReady.Cli/bin/Release/net10.0-windows/ramready.exe`，WSL 可直接呼叫。

### 給 AI 代理：prepare

```bash
ramready prepare --max-load 80 && dotnet test
```

只在呼叫的當下檢查一次，沒有背景監控。使用率低於門檻就直接通過；達到門檻才回收**一次**，最多等 60 秒。仍然太滿時回傳 3 並列出占用最多的程式，不會重試。間隔內（預設 10 分鐘）再次呼叫也不會重複回收。

### 設定檔

`%LOCALAPPDATA%\ramready\config.json`，沒有這個檔案就用以下預設值；內容有誤會報錯。命令列選項優先於設定檔。

```json
{
  "maxLoadPercent": 80,
  "reclaimIntervalMinutes": 10,
  "exclude": []
}
```

`maxLoadPercent` 與 `reclaimIntervalMinutes` 只影響 `prepare`；`exclude` 影響所有全面回收。

| 選項 | 說明 |
|---|---|
| `--all` | 處理所有可處理的程序，包含前景程式；不能與 `--process` 併用 |
| `--exclude` | 全面回收時保留的程序，以逗號分隔名稱或 PID；沒對應到會警告 |
| `--details` | 全面回收時列出每個程序的結果；預設只有各類合計 |
| `--max-load` | `prepare` 的使用率門檻，1～99 |
| `--dry-run` | 只預覽 |
| `--all-matching` | 名稱對應多個程序時全部處理；沒加就拒絕 |
| `--observe` | 回收後觀察秒數，0～300，預設 60；在 0、10、30、60、300 秒取樣 |
| `--timeout` | 逾時秒數，預設為觀察時間加 30 |
| `--interval` | `record` 的取樣間隔秒數，預設 1 |

## 回收實際上做了什麼

把頁面移出該程序的工作集，**不會**減少它要求的記憶體。內容移到待命或已修改清單，程式再用到就搬回來，期間可能卡頓。私有且改過的頁面會先進已修改清單，要寫出或壓縮後才算可用，因此可用記憶體不一定立刻增加。

若認可記憶體（Commit）接近上限，回收沒有幫助，`check` 會回傳 4。

## 保護

- `reclaim` 沒有 `--execute` 時只預覽；`ramready` 與 `prepare` 會直接執行，打錯選項時報錯而不回收。
- 系統程序、防毒、WSL 虛擬機與 `Memory Compression` 固定受保護，無法解除。
- 全面回收與同一程序的回收都有 120 秒冷卻，同時只允許一個回收在執行。冷卻紀錄在 `%LOCALAPPDATA%\ramready\cooldown.json`。
- 只要求查詢與調整工作集的權限，不讀寫其他程序的記憶體。

## 權限

一般權限可處理自己帳號開啟的程式。系統服務與以系統管理員身分執行的程式會列為 `accessDenied`；全面回收時這不算失敗。需要更完整的範圍時，可從系統管理員終端機執行同一個指令。

## 結束代碼

| 代碼 | 意思 |
|---|---|
| 0 | 成功或檢查通過 |
| 2 | 參數錯誤 |
| 3 | 可用記憶體不足 |
| 4 | 認可空間不足，不要回收，應關閉程式 |
| 5 | 權限不足 |
| 6 | 找不到目標或名稱不唯一 |
| 7 | 目標受保護 |
| 8 | 冷卻中或已有其他回收在執行 |
| 9 | 逾時或取消 |
| 10 | 原型不提供這個機制 |
| 11 | 部分成功 |
| 20 | 內部錯誤 |

## JSON

加上 `--json` 後，成功與失敗都輸出一個 JSON 物件，大小為位元組整數，讀不到的欄位是 `null`。`record` 的檔案每行一筆：第一行是環境資訊，之後每行是一次取樣。

## 測試

```powershell
dotnet test -m:1
```

真實回收測試只針對測試自己啟動的 `RamReady.TestTarget`。
