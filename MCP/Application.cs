using System;
using Autodesk.Revit.UI;
using System.Reflection;
using RevitMCP.Core;
using RevitMCP.Configuration;
using Autodesk.Revit.UI.Events;

namespace RevitMCP
{
    public class Application : IExternalApplication
    {
        private static SocketService _socketService;
        private static UIApplication _uiApp;
        private static bool _isServiceAutoStarted = false;

        public static SocketService SocketService => _socketService;
        public static UIApplication UIApp => _uiApp;
        public static PushButton ToggleButton { get; private set; }

        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                // 初始化配置管理器
                _ = ConfigManager.Instance;
                
                // 記錄啟動
                Logger.Info("RevitMCP Plugin 正在啟動...");

                // 建立功能區面板
                RibbonPanel panel = application.CreateRibbonPanel("MCP Tools");
                
                string assemblyPath = Assembly.GetExecutingAssembly().Location;

                // 1. MCP 服務切換按鈕 (Toggle)
                PushButtonData toggleButtonData = new PushButtonData(
                    "MCPToggle",
                    "MCP: 關閉 🔴",
                    assemblyPath,
                    "RevitMCP.Commands.ToggleServiceCommand");
                toggleButtonData.ToolTip = "啟動或停止 MCP WebSocket 服務";
                ToggleButton = panel.AddItem(toggleButtonData) as PushButton;

                // 2. 開啟日誌按鈕
                PushButtonData logButtonData = new PushButtonData(
                    "OpenLog",
                    "開啟\n日誌",
                    assemblyPath,
                    "RevitMCP.Commands.OpenLogCommand");
                logButtonData.ToolTip = "開啟 MCP 執行日誌";
                panel.AddItem(logButtonData);

                // 3. 設定按鈕
                PushButtonData settingsButtonData = new PushButtonData(
                    "MCPSettings",
                    "MCP\n設定",
                    assemblyPath,
                    "RevitMCP.Commands.SettingsCommand");
                settingsButtonData.ToolTip = "開啟 MCP 設定視窗";
                panel.AddItem(settingsButtonData);

                // 4. 切換/釋放連線按鈕
                PushButtonData switchButtonData = new PushButtonData(
                    "MCPSwitch",
                    "切換/\n釋放連線",
                    assemblyPath,
                    "RevitMCP.Commands.SwitchConnectionCommand");
                switchButtonData.ToolTip = "關閉目前連線，讓下一個重新連線的 MCP 客戶端取得連線（無法指定特定客戶端）";
                panel.AddItem(switchButtonData);

                // 初始化 ExternalEventManager (必須在 UI 執行緒建立)
                _ = ExternalEventManager.Instance;

                // 註冊 Process 退出事件
                AppDomain.CurrentDomain.ProcessExit += (s, e) => EmergencyStopSocket();

                // 註冊 Idling 事件，在 Revit 啟動並準備就緒時自動啟動 MCP 服務
                application.Idling += OnIdling;

                Logger.Info("RevitMCP Plugin 已成功載入");

                // 取消原本的手動提示視窗，改為自動啟動
                // TaskDialog.Show("RevitMCP", "RevitMCP Plugin 已載入...");
                
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Logger.Error("載入 MCP Tools 失敗", ex);
                TaskDialog.Show("錯誤", "載入 MCP Tools 失敗: " + ex.Message);
                return Result.Failed;
            }
        }

        private void OnIdling(object sender, IdlingEventArgs e)
        {
            if (sender is UIApplication uiApp)
            {
                // 只執行一次
                uiApp.Idling -= OnIdling;
                
                if (!_isServiceAutoStarted)
                {
                    _isServiceAutoStarted = true;
                    Logger.Info("Revit 已就緒，自動啟動 MCP 服務...");
                    StartMCPService(uiApp, silent: true);
                }
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            try
            {
                EmergencyStopSocket();
                return Result.Succeeded;
            }
            catch
            {
                return Result.Failed;
            }
        }

        /// <summary>
        /// 緊急釋放 Socket 服務。同時被 OnShutdown 和 ProcessExit 呼叫，
        /// 內部有 null check 防止重複執行。
        /// </summary>
        private static void EmergencyStopSocket()
        {
            try
            {
                if (_socketService != null)
                {
                    _socketService.Stop();
                    _socketService = null;
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"EmergencyStopSocket failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 啟動 MCP 服務
        /// </summary>
        public static void StartMCPService(UIApplication uiApp, bool silent = false)
        {
            try
            {
                _uiApp = uiApp;
                var settings = ConfigManager.Instance.Settings;

                if (_socketService != null && _socketService.IsRunning)
                {
                    if (!silent)
                    {
                        TaskDialog.Show("MCP 服務", "服務已在執行中。");
                    }
                    return;
                }

                // 建立 Socket 服務
                _socketService = new SocketService(settings);

                // 訂閱命令接收事件
                _socketService.CommandReceived += OnCommandReceived;

                // 啟動服務
                _socketService.StartAsync().ConfigureAwait(false);

                // 更新設定
                settings.IsEnabled = true;
                ConfigManager.Instance.SaveSettings();

                // 更新按鈕狀態
                if (ToggleButton != null)
                {
                    ToggleButton.ItemText = "MCP: 開啟 🟢";
                }
            }
            catch (Exception ex)
            {
                if (!silent)
                {
                    TaskDialog.Show("錯誤", $"啟動 MCP 服務失敗: {ex.Message}");
                }
                Logger.Error("啟動 MCP 服務失敗", ex);
            }
        }

        /// <summary>
        /// 停止 MCP 服務
        /// </summary>
        public static void StopMCPService()
        {
            try
            {
                if (_socketService != null)
                {
                    _socketService.Stop();
                    _socketService = null;
                }

                var settings = ConfigManager.Instance.Settings;
                settings.IsEnabled = false;
                ConfigManager.Instance.SaveSettings();

                // 更新按鈕狀態
                if (ToggleButton != null)
                {
                    ToggleButton.ItemText = "MCP: 關閉 🔴";
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("錯誤", $"停止 MCP 服務失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 處理接收到的命令
        /// </summary>
        private static async void OnCommandReceived(object sender, Models.RevitCommandRequest request)
        {
            // 使用外部事件在 Revit UI 執行緒執行命令
            ExternalEventManager.Instance.ExecuteCommand((uiApp) =>
            {
                try
                {
                    var executor = new CommandExecutor(uiApp  );
                    var response = executor.ExecuteCommand(request);

                    // 發送回應
                    _socketService?.SendResponseAsync(response).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    var errorResponse = new Models.RevitCommandResponse
                    {
                        Success = false,
                        Error = ex.Message,
                        RequestId = request.RequestId
                    };

                    _socketService?.SendResponseAsync(errorResponse).ConfigureAwait(false);
                }
            });
        }
    }
}
