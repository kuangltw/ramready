# devmem

Windows 記憶體檢查與回收工具的**原型**，給遊戲開發者與 AI 代理使用。只使用 Microsoft 正式公開的 API，不連網、不寫登錄檔、不需要系統管理員權限。

## 狀態

已實作並測試：讀取現況、資源檢查、持續記錄，以及縮減**指定程序**的工作集。

沒有提供：全系統工作集、檔案快取、待命清單、已修改頁面的回收，以及 GUI、常駐與自動回收。

## 使用

```powershell
dotnet build -c Release
devmem status --json --top 10
devmem check --min-available 16GB --min-commit-headroom 8GB
devmem record --duration 300 --out run1.jsonl --process PathOfExile
devmem reclaim --mechanism process-ws --process <PID>             # 只預覽
devmem reclaim --mechanism process-ws --process <PID> --execute   # 真的執行
```

執行檔在 `src/Devmem.Cli/bin/Release/net10.0-windows/devmem.exe`，WSL 可直接呼叫。

| 選項 | 說明 |
|---|---|
| `--all-matching` | 名稱對應多個程序時全部處理；沒加就拒絕 |
| `--observe` | 回收後觀察秒數，0～300，預設 60；在 0、10、30、60、300 秒取樣 |
| `--timeout` | 逾時秒數，預設為觀察時間加 30 |
| `--interval` | `record` 的取樣間隔秒數，預設 1 |

## 回收實際上做了什麼

把頁面移出該程序的工作集，**不會**減少它要求的記憶體。內容移到待命或已修改清單，程式再用到就搬回來，期間可能卡頓。私有且改過的頁面會先進已修改清單，要寫出或壓縮後才算可用，因此可用記憶體不一定立刻增加。

若認可記憶體（Commit）接近上限，回收沒有幫助，`check` 會回傳 4。

## 保護

- 沒有 `--execute` 一律只預覽。
- 系統程序、防毒、WSL 虛擬機與 `Memory Compression` 固定受保護，無法解除。
- 同一程序 120 秒內不重複回收，同時只允許一個回收在執行。冷卻紀錄在 `%LOCALAPPDATA%\devmem\cooldown.json`。
- 只要求查詢與調整工作集的權限，不讀寫其他程序的記憶體。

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

真實回收測試只針對測試自己啟動的 `Devmem.TestTarget`。
