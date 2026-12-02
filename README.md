# Momo · Codex 桌面小寵物

Momo 是一隻 Windows 桌面小寵物，會在 Codex 做完一輪工作時提醒你，並讓你從同一個面板查看用量、選擇聊天和回覆。

## 解決什麼問題

同時讓 Codex 跑多個聊天時，常得切回視窗逐一查看進度，再找出要回覆的那個聊天。Momo 把完成通知放在桌面，並在回覆框上方顯示聊天名稱、ID 和工作目錄。適合一邊等 Codex、一邊處理其他工作的人。

## 功能特色

- **桌面提醒**會顯示已完成的聊天名稱，點通知即可切換到該聊天。Momo 會隨工作狀態變換動作，還可拖到桌面上順手的位置。
- **搜尋與切換聊天**支援中英文名稱或部分聊天 ID。每個聊天各自保留回覆草稿，送出前可在右側確認回覆對象。
- **直接回覆**會把文字排入指定聊天的 Codex 佇列。Codex 工作中也可排隊，等目前回合結束後處理。
- **訂閱用量**會自動辨識方案，顯示 Codex 有提供的五小時或每週額度、已用與剩餘比例，以及台北時間的重設時間。用量每分鐘更新，也可按 `↻` 手動刷新。

## 作品截圖

以下是 Windows 原型的介面，使用示範聊天和額度資料。

### 系統畫面

![Momo 的桌面浮窗顯示 Codex 完成通知與未讀數量](docs/screenshots/momo-desktop.png)

Codex 完成一輪工作時，桌面上的 Momo 會顯示是哪個聊天完成了。點擊通知即可在面板中查看結果。

### 工具畫面

![Momo 主面板顯示聊天清單、五小時和每週額度、選定聊天與草稿](docs/screenshots/momo-panel.png)

左側提供搜尋、通知和帳戶用量，右側顯示回覆對象、最近訊息及草稿。

### 操作結果

![搜尋「網站」後選取結果，面板顯示指定聊天工作中且回覆已排入佇列](docs/screenshots/momo-queued.png)

輸入「網站」找到「設計個人網站」，點選後送出草稿。收到 Codex 收據時，面板顯示已排入該聊天的佇列。

## 使用方式

### 安裝與啟動

1. 在 Windows 安裝 Node.js（最低 22.13，建議 24），並開啟 ChatGPT 桌面版的 Codex，登入並建立至少一個本機聊天。[Node.js 下載](https://nodejs.org/en/download) · [Windows 桌面版安裝說明](https://learn.chatgpt.com/docs/app/windows)
2. 從原始碼建置需安裝 **.NET 10 SDK**。若已取得完整的 `output/CodexPet/` 建置資料夾，執行時只需 **.NET 10 Desktop Runtime**。[.NET 10 下載](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
3. 若尚未建置，在專案根目錄的 PowerShell 執行下方指令。完成後雙擊 `Start-Pet.cmd`，或開啟 `output/CodexPet/CodexPet.exe`。

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1
   ```

### 第一次試用

1. 點一下桌面上的 Momo，開啟聊天面板。按「試試通知」可以播放完成通知的示範。
2. 從左側選擇聊天，也可用 `Ctrl+F` 聚焦搜尋框，按 `Esc` 或 `×` 清除搜尋。
3. 確認右側的回覆對象後輸入訊息，按「傳送回覆」或 `Ctrl+Enter`。`Enter` 用來換行。「複製並開啟」則會把草稿放到剪貼簿並開啟指定聊天，接著由你在 Codex 貼上並送出。
4. 收起面板後，桌面小寵物會繼續監看。要離開時，右鍵點 Momo 並選「結束小寵物」，或按面板右下角同名按鈕。

這個原型的清單與搜尋範圍為最近 40 個可讀取的本機聊天。若 Codex 已暫停或中斷，請開啟原聊天查看待處理訊息。若顯示「傳送結果待確認」，先檢查原聊天與佇列，再按「已在 Codex 確認，可重試」。

## 技術選型

| 技術 | 為什麼選它 |
| --- | --- |
| C#、.NET 10 與 WPF | 適合做 Windows 上的透明置頂浮窗、拖曳、動畫與原生文字輸入。 |
| Node.js 與內建 SQLite | 用同一個橋接程式讀取本機聊天資料、追蹤 JSONL 完成事件，並和 Codex App Server 交換訊息。專案使用 Node.js 內建模組。 |
| Codex App Server | 沿用本機 Codex 的登入、聊天和訊息佇列。開啟聊天時使用該聊天 ID 對應的桌面連結。 |
| PNG 與 ImageGen | 生成待機、工作、完成和等待回覆四種姿勢，WPF 依狀態從同一張透明角色圖取用對應姿勢。[角色圖](assets/momo-sprites.png) · [生成提示詞](assets/IMAGE_PROMPT.txt) |

## 開發過程

這個專案用 Codex 協助開發。我先以桌面浮窗、完成提醒和回覆三個流程做出可執行原型，再透過實際操作回報，逐步修正開啟聊天、傳送及搜尋並加入訂閱用量。

- **指定聊天開不起來。** Codex 檢查 Windows 的 `codex://` 註冊，找到缺少開啟指令的問題，改用已安裝的桌面程式直接開啟指定聊天。
- **回覆被原聊天的寫入鎖擋住。** Codex 重現錯誤並確認原桌面程式持有聊天，改用 `thread/queue/add` 將回覆交給原聊天，再用一則測試訊息確認成功收到回覆。[Codex 佇列實作](https://github.com/openai/codex/blob/main/codex-rs/ext/queue/src/service.rs)
- **搜尋框無法輸入。** Codex 改用原生 WPF 輸入框，鍵入時只更新聊天清單，並檢查中文、英文、聊天 ID、定時更新與草稿保留。

## 資料與權限

| 項目 | 讀取、儲存或傳送的資料 |
| --- | --- |
| 本機聊天 | 以一般使用者權限開啟 `%USERPROFILE%/.codex` 下的 `state_*.sqlite`、`session_index.jsonl` 及聊天的 JSONL 紀錄，僅供讀取。若設定 `CODEX_HOME` 則使用該目錄。聊天 ID、名稱、工作目錄、近期訊息及完成狀態用於面板和通知。 |
| 登入與用量 | 透過本機 App Server 的 `account/read` 和 `account/rateLimits/read` 使用 Codex 已登入的帳戶。登入憑證由 Codex 管理，Momo 面板只接收登入類型、方案和額度資料。 [App Server 文件](https://learn.chatgpt.com/docs/app-server#6-rate-limits-chatgpt) |
| 回覆與剪貼簿 | 按「傳送回覆」會把選定聊天 ID、請求 ID 和你輸入的文字交給本機 Codex 佇列，由 Codex 在原聊天使用相應的對話上下文處理。按「複製並開啟」會把該草稿寫入 Windows 剪貼簿。 |
| 網路連線 | Momo 使用標準輸入輸出或本機通訊端和 Codex 溝通，並以 `codex://threads/<聊天 ID>` 開啟桌面聊天。ChatGPT 登入模式下，帳戶用量和模型請求等網路通訊由 Codex 負責，ChatGPT 服務的預設位址為 `https://chatgpt.com/backend-api/`，實際端點依 Codex 與模型供應商設定。 [Codex 預設設定](https://github.com/openai/codex/blob/main/codex-rs/config/defaults.toml) |
| 本機設定與紀錄 | `output/CodexPet/data/state.json` 以明文儲存視窗位置、選定聊天、草稿與待確認狀態。`send.log` 記錄時間、聊天 ID、請求 ID、字數和傳送狀態，其他診斷紀錄可能包含本機路徑或錯誤細節。分享程式或截圖時請保留這些資料在本機。 |

## 專案結構與檢查

- `src/` 包含 WPF 介面和桌面啟動整合。
- `bridge/` 包含聊天監看、回覆佇列、用量查詢與測試。
- `assets/` 包含透明角色圖和生成提示詞。
- `docs/screenshots/` 包含 README 展示畫面。

如需指定執行檔，可設定 `NODE_BIN`、`CODEX_BIN` 或 `CODEX_DESKTOP_BIN` 為各自的完整路徑。以下指令可在專案根目錄執行橋接程式的測試。

```powershell
node --test bridge/bridge.test.mjs bridge/usage.test.mjs
```
