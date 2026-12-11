using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        private class RibbonButtonEntry
        {
            public string Tab { get; set; }
            public string Panel { get; set; }
            public string Title { get; set; }
            public string CommandId { get; set; }
            public bool CanPost { get; set; }
        }

        private static object GetPropValue(object obj, string propName)
        {
            if (obj == null) return null;
            try
            {
                PropertyInfo prop = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                return prop?.GetValue(obj, null);
            }
            catch
            {
                return null;
            }
        }

        private static string GetStringProp(object obj, string propName)
        {
            return GetPropValue(obj, propName) as string;
        }

        private static string NormalizeButtonText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ").Trim();
        }

        private void CollectRibbonItems(
            IEnumerable items,
            string tabTitle,
            string panelTitle,
            HashSet<string> seenIds,
            List<RibbonButtonEntry> results)
        {
            if (items == null) return;

            foreach (var item in items)
            {
                if (item == null) continue;

                string id = GetStringProp(item, "Id");
                string rawText = GetStringProp(item, "Text")
                    ?? GetStringProp(item, "AutomationName")
                    ?? GetStringProp(item, "Name")
                    ?? "";
                string title = NormalizeButtonText(rawText);

                if (!string.IsNullOrEmpty(id) && !seenIds.Contains(id))
                {
                    RevitCommandId cmdId = null;
                    try
                    {
                        cmdId = RevitCommandId.LookupCommandId(id);
                    }
                    catch
                    {
                        cmdId = null;
                    }

                    if (cmdId != null)
                    {
                        bool canPost = false;
                        try
                        {
                            canPost = _uiApp.CanPostCommand(cmdId);
                        }
                        catch
                        {
                            canPost = false;
                        }

                        seenIds.Add(id);
                        results.Add(new RibbonButtonEntry
                        {
                            Tab = tabTitle,
                            Panel = panelTitle,
                            Title = string.IsNullOrEmpty(title) ? id : title,
                            CommandId = id,
                            CanPost = canPost
                        });
                    }
                }

                // 遞迴展開容器型按鈕（RibbonRowPanel、RibbonSplitButton、RibbonMenuButton 等）
                if (GetPropValue(item, "Items") is IEnumerable childItems)
                {
                    CollectRibbonItems(childItems, tabTitle, panelTitle, seenIds, results);
                }
            }
        }

        private List<RibbonButtonEntry> ScanRibbonCommands(string tabFilter, string keywordFilter, bool onlyPostable)
        {
            var results = new List<RibbonButtonEntry>();

            Assembly adWinAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name.Equals("AdWindows", StringComparison.OrdinalIgnoreCase));
            if (adWinAsm == null)
            {
                throw new Exception("找不到 AdWindows 組件，無法讀取 Revit Ribbon。");
            }

            Type compMgrType = adWinAsm.GetType("Autodesk.Windows.ComponentManager");
            PropertyInfo ribbonProp = compMgrType?.GetProperty("Ribbon", BindingFlags.Public | BindingFlags.Static);
            object ribbon = ribbonProp?.GetValue(null, null);
            if (ribbon == null)
            {
                throw new Exception("無法取得 Revit RibbonControl 實例。");
            }

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (GetPropValue(ribbon, "Tabs") is IEnumerable tabs)
            {
                foreach (var tab in tabs)
                {
                    if (tab == null) continue;

                    string tabTitle = NormalizeButtonText(GetStringProp(tab, "Title") ?? GetStringProp(tab, "Name") ?? "");
                    string tabId = GetStringProp(tab, "Id") ?? "";

                    if (!string.IsNullOrEmpty(tabFilter))
                    {
                        bool tabMatched =
                            tabTitle.IndexOf(tabFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tabId.IndexOf(tabFilter, StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!tabMatched) continue;
                    }

                    if (GetPropValue(tab, "Panels") is IEnumerable panels)
                    {
                        foreach (var panel in panels)
                        {
                            if (panel == null) continue;
                            object source = GetPropValue(panel, "Source");
                            if (source == null) continue;

                            string panelTitle = NormalizeButtonText(GetStringProp(source, "Title") ?? GetStringProp(source, "Name") ?? "");
                            if (GetPropValue(source, "Items") is IEnumerable items)
                            {
                                CollectRibbonItems(items, tabTitle, panelTitle, seenIds, results);
                            }
                        }
                    }
                }
            }

            IEnumerable<RibbonButtonEntry> filtered = results;
            if (onlyPostable)
            {
                filtered = filtered.Where(r => r.CanPost);
            }

            if (!string.IsNullOrEmpty(keywordFilter))
            {
                string kwNoSpace = keywordFilter.Replace(" ", "");
                filtered = filtered.Where(r =>
                    r.Title.IndexOf(keywordFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    r.Title.Replace(" ", "").IndexOf(kwNoSpace, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    r.Panel.IndexOf(keywordFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    r.CommandId.IndexOf(keywordFilter, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            return filtered.ToList();
        }

        private JObject ListRibbonCommands(JObject parameters)
        {
            try
            {
                string tabName = parameters?["tabName"]?.Value<string>();
                string keyword = parameters?["keyword"]?.Value<string>();
                bool onlyPostable = parameters?["onlyPostable"]?.Value<bool>() ?? true;

                var list = ScanRibbonCommands(tabName, keyword, onlyPostable);

                var arr = new JArray();
                foreach (var item in list)
                {
                    arr.Add(new JObject
                    {
                        ["Tab"] = item.Tab,
                        ["Panel"] = item.Panel,
                        ["Title"] = item.Title,
                        ["CommandId"] = item.CommandId,
                        ["CanPost"] = item.CanPost
                    });
                }

                return new JObject
                {
                    ["Success"] = true,
                    ["Count"] = list.Count,
                    ["Commands"] = arr
                };
            }
            catch (Exception ex)
            {
                return new JObject
                {
                    ["Success"] = false,
                    ["Error"] = $"讀取 Ribbon 按鈕失敗：{ex.Message}"
                };
            }
        }

        private JObject RunRibbonCommand(JObject parameters)
        {
            try
            {
                string commandIdStr = parameters?["commandId"]?.Value<string>();
                string buttonName = parameters?["buttonName"]?.Value<string>();
                string tabName = parameters?["tabName"]?.Value<string>();

                RibbonButtonEntry matchedEntry = null;

                if (string.IsNullOrWhiteSpace(commandIdStr))
                {
                    if (string.IsNullOrWhiteSpace(buttonName))
                    {
                        return new JObject
                        {
                            ["Success"] = false,
                            ["Error"] = "請提供 commandId 或 buttonName（按鈕名稱關鍵字）。"
                        };
                    }

                    var candidates = ScanRibbonCommands(tabName, buttonName, onlyPostable: true);
                    if (candidates.Count == 0)
                    {
                        return new JObject
                        {
                            ["Success"] = false,
                            ["Error"] = $"找不到可執行的按鈕「{buttonName}」（分頁篩選：{tabName ?? "不限"}）。請先使用 list_ribbon_commands 查詢正確名稱或 CommandId。"
                        };
                    }

                    if (candidates.Count > 1)
                    {
                        string bnNoSpace = buttonName.Replace(" ", "");
                        var exact = candidates.Where(c =>
                            c.Title.Equals(buttonName, StringComparison.OrdinalIgnoreCase) ||
                            c.Title.Replace(" ", "").Equals(bnNoSpace, StringComparison.OrdinalIgnoreCase)).ToList();

                        if (exact.Count == 1)
                        {
                            matchedEntry = exact[0];
                        }
                        else
                        {
                            var candArr = new JArray();
                            foreach (var c in candidates)
                            {
                                candArr.Add(new JObject
                                {
                                    ["Tab"] = c.Tab,
                                    ["Panel"] = c.Panel,
                                    ["Title"] = c.Title,
                                    ["CommandId"] = c.CommandId
                                });
                            }
                            return new JObject
                            {
                                ["Success"] = false,
                                ["Error"] = $"找到 {candidates.Count} 個符合「{buttonName}」的按鈕，請提供更精確的名稱或直接傳入 commandId。",
                                ["Candidates"] = candArr
                            };
                        }
                    }
                    else
                    {
                        matchedEntry = candidates[0];
                    }

                    commandIdStr = matchedEntry.CommandId;
                }

                RevitCommandId revitCmdId = RevitCommandId.LookupCommandId(commandIdStr);
                if (revitCmdId == null)
                {
                    return new JObject
                    {
                        ["Success"] = false,
                        ["Error"] = $"找不到 CommandId：{commandIdStr}"
                    };
                }

                if (!_uiApp.CanPostCommand(revitCmdId))
                {
                    return new JObject
                    {
                        ["Success"] = false,
                        ["Error"] = $"目前視圖或狀態無法執行此按鈕（CanPostCommand = false）：{commandIdStr}"
                    };
                }

                _uiApp.PostCommand(revitCmdId);

                return new JObject
                {
                    ["Success"] = true,
                    ["CommandId"] = commandIdStr,
                    ["Tab"] = matchedEntry?.Tab ?? "",
                    ["Panel"] = matchedEntry?.Panel ?? "",
                    ["Title"] = matchedEntry?.Title ?? commandIdStr,
                    ["Message"] = matchedEntry != null
                        ? $"已觸發按鈕「{matchedEntry.Title}」（{matchedEntry.Tab} > {matchedEntry.Panel}）。"
                        : $"已觸發指令：{commandIdStr}。"
                };
            }
            catch (Exception ex)
            {
                return new JObject
                {
                    ["Success"] = false,
                    ["Error"] = $"觸發 Ribbon 按鈕失敗：{ex.Message}"
                };
            }
        }
    }
}
