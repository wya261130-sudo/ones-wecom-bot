// native/Program.cs — ONES -> 企业微信群 多任务定时推送助手（单文件原生 EXE，每任务独立配置视图与 Webhook，关窗即停）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace OnesWecomBot
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;

            var argSet = new HashSet<string>(args, StringComparer.OrdinalIgnoreCase);
            if (argSet.Contains("--run") || argSet.Contains("--dry-run") || argSet.Contains("--test-wecom"))
            {
                return RunCliMode(argSet).GetAwaiter().GetResult();
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        private static async Task<int> RunCliMode(HashSet<string> args)
        {
            try
            {
                var cfg = BotConfig.Load();
                var tasks = ScheduleHelper.LoadTasks(cfg);
                var first = tasks.FirstOrDefault(t => t.Enabled) ?? tasks.FirstOrDefault();
                if (first == null) throw new Exception("没有可执行的推送任务。");

                var runCfg = cfg.CloneForTask(first);
                if (args.Contains("--test-wecom"))
                {
                    Logger.Info("开始发送企业微信测试消息...");
                    await WecomSender.SendTestAsync(runCfg);
                    Logger.Info("企业微信测试消息发送成功。");
                    return 0;
                }

                bool dryRun = args.Contains("--dry-run");
                if (first.IsCustomMessage())
                {
                    string preview = WecomSender.BuildCustomPayloadPreview(first);
                    if (dryRun)
                    {
                        Logger.Info("=== 预览自定义消息 ===\r\n" + preview);
                        return 0;
                    }
                    await WecomSender.SendCustomTaskAsync(first);
                    Logger.Info("自定义消息推送成功。");
                    return 0;
                }

                Logger.Info(string.Format("开始拉取 ONES 视图 ({0}/{1})，模式={2}", runCfg.TeamUUID, runCfg.ViewUUID, dryRun ? "dry-run" : "push"));
                var client = new OnesClient(runCfg);
                var result = await client.FetchViewTasksAsync();
                Logger.Info(string.Format("拉取完成：视图=\"{0}\"，共 {1} 条工作项", result.ViewName, result.Tasks.Count));

                var messages = first.IsOnesDetail()
                    ? Formatter.FormatGroupedScheduleMessages(runCfg, result.ViewName, result.Tasks, first.OnlyUnscheduled)
                    : Formatter.FormatSummaryMessages(runCfg, result.ViewName, result.Tasks);
                if (dryRun)
                {
                    for (int i = 0; i < messages.Count; i++)
                    {
                        Logger.Info(string.Format("=== 预览消息 {0}/{1} ({2} bytes) ===\r\n{3}", i + 1, messages.Count, Encoding.UTF8.GetByteCount(messages[i]), messages[i]));
                    }
                    return 0;
                }

                await WecomSender.SendMessagesAsync(runCfg.WecomWebhookUrl, messages);
                Logger.Info(string.Format("推送成功，共发送 {0} 条消息到企业微信群。", messages.Count));
                return 0;
            }
            catch (Exception ex)
            {
                Logger.Error(ex.Message);
                return 1;
            }
        }
    }

    internal static class AppPaths
    {
        public static string ExePath { get { return Process.GetCurrentProcess().MainModule.FileName; } }
        public static string ExeDir { get { return Path.GetDirectoryName(ExePath) ?? Environment.CurrentDirectory; } }

        public static string DataDir
        {
            get
            {
                string localEnv = Path.Combine(ExeDir, ".env");
                if (File.Exists(localEnv)) return ExeDir;

                string appData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OnesWecomBot"
                );
                Directory.CreateDirectory(appData);
                return appData;
            }
        }

        public static string EnvPath { get { return Path.Combine(DataDir, ".env"); } }
        public static string TasksPath { get { return Path.Combine(DataDir, "tasks.json"); } }

        public static string LogsDir
        {
            get
            {
                string dir = Path.Combine(DataDir, "logs");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }
    }

    internal static class Logger
    {
        public static void Info(string msg) { Write("INFO", msg); }
        public static void Error(string msg) { Write("ERROR", msg); }

        private static void Write(string level, string msg)
        {
            string line = string.Format("[{0:yyyy-MM-dd HH:mm:ss}] [{1}] {2}", DateTime.Now, level, msg);
            try
            {
                string file = Path.Combine(AppPaths.LogsDir, string.Format("run-{0:yyyy-MM-dd}.log", DateTime.Now));
                File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }

    internal class BotConfig
    {
        public string BaseUrl = "";
        public string TeamUUID = "";
        public string ViewUUID = "";
        public string ViewUrl = "";
        public string Email = "";
        public string Password = "";
        public string WecomWebhookUrl = "";
        public string ReportTitle = "";

        public BotConfig CloneForTask(PushTask task)
        {
            var c = new BotConfig
            {
                BaseUrl = BaseUrl,
                TeamUUID = TeamUUID,
                ViewUUID = ViewUUID,
                ViewUrl = ViewUrl,
                Email = Email,
                Password = Password,
                WecomWebhookUrl = !string.IsNullOrWhiteSpace(task.WebhookUrl) ? task.WebhookUrl.Trim() : WecomWebhookUrl,
                ReportTitle = ReportTitle
            };
            if (!string.IsNullOrWhiteSpace(task.ViewUrl))
            {
                c.ParseFromViewUrl(task.ViewUrl);
            }
            return c;
        }

        public static BotConfig Load()
        {
            var cfg = new BotConfig();
            var map = ReadDotEnv(AppPaths.EnvPath);

            if (map.ContainsKey("ONES_BASE_URL") && !string.IsNullOrWhiteSpace(map["ONES_BASE_URL"]))
                cfg.BaseUrl = map["ONES_BASE_URL"].Trim().TrimEnd('/');
            if (map.ContainsKey("ONES_TEAM_UUID") && !string.IsNullOrWhiteSpace(map["ONES_TEAM_UUID"]))
                cfg.TeamUUID = map["ONES_TEAM_UUID"].Trim();
            if (map.ContainsKey("ONES_VIEW_UUID") && !string.IsNullOrWhiteSpace(map["ONES_VIEW_UUID"]))
                cfg.ViewUUID = map["ONES_VIEW_UUID"].Trim();
            if (map.ContainsKey("ONES_VIEW_URL") && !string.IsNullOrWhiteSpace(map["ONES_VIEW_URL"]))
            {
                cfg.ViewUrl = map["ONES_VIEW_URL"].Trim();
                if (string.IsNullOrWhiteSpace(cfg.BaseUrl) || string.IsNullOrWhiteSpace(cfg.TeamUUID))
                    cfg.ParseFromViewUrl(cfg.ViewUrl);
            }
            else if (!string.IsNullOrWhiteSpace(cfg.BaseUrl) && !string.IsNullOrWhiteSpace(cfg.TeamUUID) && !string.IsNullOrWhiteSpace(cfg.ViewUUID))
            {
                cfg.ViewUrl = string.Format("{0}/project/#/workspace/team/{1}/filter/view/{2}", cfg.BaseUrl, cfg.TeamUUID, cfg.ViewUUID);
            }

            if (map.ContainsKey("ONES_EMAIL")) cfg.Email = map["ONES_EMAIL"].Trim();
            if (map.ContainsKey("ONES_PASSWORD")) cfg.Password = map["ONES_PASSWORD"].Trim();
            if (map.ContainsKey("WECOM_WEBHOOK_URL")) cfg.WecomWebhookUrl = map["WECOM_WEBHOOK_URL"].Trim();
            if (map.ContainsKey("REPORT_TITLE")) cfg.ReportTitle = map["REPORT_TITLE"].Trim();

            return cfg;
        }

        public void ApplyServerInput(string raw)
        {
            string input = (raw ?? "").Trim();
            if (string.IsNullOrEmpty(input))
            {
                BaseUrl = "";
                return;
            }
            if (!input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                input = "https://" + input;
            }
            var mBase = Regex.Match(input, @"^(https?://[^/?#]+)");
            if (mBase.Success)
            {
                string newBase = mBase.Groups[1].Value.TrimEnd('/');
                bool hostChanged = !string.IsNullOrEmpty(BaseUrl) && !string.Equals(BaseUrl, newBase, StringComparison.OrdinalIgnoreCase);
                BaseUrl = newBase;

                var mTeam = Regex.Match(input, @"/team/([^/?#]+)");
                if (mTeam.Success)
                {
                    TeamUUID = mTeam.Groups[1].Value;
                }
                else if (hostChanged)
                {
                    TeamUUID = "";
                }

                var mView = Regex.Match(input, @"/team/([^/]+)/filter/view/([^/?#]+)");
                if (mView.Success)
                {
                    ViewUUID = mView.Groups[2].Value;
                    ViewUrl = string.Format("{0}/project/#/workspace/team/{1}/filter/view/{2}", BaseUrl, TeamUUID, ViewUUID);
                }
            }
        }

        public void ParseFromViewUrl(string url)
        {
            ViewUrl = (url ?? "").Trim();
            var mBase = Regex.Match(ViewUrl, @"^(https?://[^/?#]+)");
            if (mBase.Success) BaseUrl = mBase.Groups[1].Value.TrimEnd('/');

            var mView = Regex.Match(ViewUrl, @"/team/([^/]+)/filter/view/([^/?#]+)");
            if (mView.Success)
            {
                TeamUUID = mView.Groups[1].Value;
                ViewUUID = mView.Groups[2].Value;
            }
        }

        public void Save()
        {
            var sb = new StringBuilder();
            sb.AppendLine("ONES_BASE_URL=" + BaseUrl);
            sb.AppendLine("ONES_TEAM_UUID=" + TeamUUID);
            sb.AppendLine("ONES_VIEW_UUID=" + ViewUUID);
            sb.AppendLine("ONES_VIEW_URL=" + ViewUrl);
            sb.AppendLine("ONES_EMAIL=" + Email);
            sb.AppendLine("ONES_PASSWORD=" + Password);
            sb.AppendLine("WECOM_WEBHOOK_URL=" + WecomWebhookUrl);
            if (!string.IsNullOrWhiteSpace(ReportTitle))
                sb.AppendLine("REPORT_TITLE=" + ReportTitle);

            File.WriteAllText(AppPaths.EnvPath, sb.ToString(), new UTF8Encoding(false));
        }

        private static Dictionary<string, string> ReadDotEnv(string path)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(path)) return map;
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
                int idx = line.IndexOf('=');
                if (idx < 1) continue;
                string k = line.Substring(0, idx).Trim();
                string v = line.Substring(idx + 1).Trim();
                if ((v.StartsWith("\"") && v.EndsWith("\"")) || (v.StartsWith("'") && v.EndsWith("'")))
                {
                    if (v.Length >= 2) v = v.Substring(1, v.Length - 2);
                }
                map[k] = v;
            }
            return map;
        }
    }

    // ─── 推送任务模型（支持 ONES 人员汇总 / ONES 排期明细 / 自定义消息）──────
    public class PushTask
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool Enabled { get; set; }
        public string TaskType { get; set; }       // "ones" | "ones_detail" | "custom"
        public string WebhookUrl { get; set; }
        public string ViewUrl { get; set; }
        public string ViewName { get; set; }
        public bool OnlyUnscheduled { get; set; }  // 排期明细模式：是否仅展示未排期项
        public string CustomContent { get; set; }  // 自定义消息正文
        public string CustomLink { get; set; }     // 可选附带链接
        public bool MentionAll { get; set; }       // 自定义消息是否 @所有人
        public bool IsOnce { get; set; }
        public string OnceDate { get; set; }
        public List<int> DaysOfWeek { get; set; }
        public string TimesText { get; set; }
        public string LastFiredSlot { get; set; }

        public PushTask()
        {
            Id = Guid.NewGuid().ToString("N").Substring(0, 8);
            Name = "新推送任务";
            Enabled = true;
            TaskType = "ones";
            WebhookUrl = "";
            ViewUrl = "";
            ViewName = "";
            OnlyUnscheduled = false;
            CustomContent = "";
            CustomLink = "";
            MentionAll = false;
            IsOnce = false;
            OnceDate = DateTime.Today.ToString("yyyy-MM-dd");
            DaysOfWeek = new List<int> { 1, 2, 3, 4, 5 };
            TimesText = "10:00";
            LastFiredSlot = "";
        }

        public bool IsCustomMessage()
        {
            return string.Equals(TaskType, "custom", StringComparison.OrdinalIgnoreCase);
        }

        public bool IsOnesDetail()
        {
            return string.Equals(TaskType, "ones_detail", StringComparison.OrdinalIgnoreCase);
        }

        public List<TimeSpan> GetParsedTimes()
        {
            return ScheduleHelper.ParseTimes(TimesText);
        }

        public string GetContentDisplay()
        {
            if (IsCustomMessage())
            {
                string raw = (CustomContent ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                if (string.IsNullOrEmpty(raw)) raw = "未填写内容";
                if (raw.Length > 14) raw = raw.Substring(0, 14) + "...";
                return "[消息] " + raw;
            }
            if (IsOnesDetail())
            {
                return "[排期] " + GetViewDisplay();
            }
            return "[汇总] " + GetViewDisplay();
        }

        public string GetViewDisplay()
        {
            if (!string.IsNullOrWhiteSpace(ViewName)) return ViewName;
            var m = Regex.Match(ViewUrl ?? "", @"/filter/view/([^/?#]+)");
            if (m.Success) return m.Groups[1].Value;
            return string.IsNullOrWhiteSpace(ViewUrl) ? "未配置" : ViewUrl;
        }

        public string GetWebhookDisplay()
        {
            if (string.IsNullOrWhiteSpace(WebhookUrl)) return "未配置";
            var m = Regex.Match(WebhookUrl, @"key=([^&]+)");
            if (m.Success)
            {
                string key = m.Groups[1].Value;
                return key.Length > 10 ? "key=" + key.Substring(0, 6) + "..." + key.Substring(key.Length - 4) : "key=" + key;
            }
            return WebhookUrl.Length > 22 ? WebhookUrl.Substring(0, 22) + "..." : WebhookUrl;
        }

        public string GetCycleSummary()
        {
            if (IsOnce) return "单次 (" + OnceDate + ")";
            var days = (DaysOfWeek ?? new List<int>()).Distinct().ToList();
            if (days.Count == 7) return "每天";
            var weekdays = new[] { 1, 2, 3, 4, 5 };
            if (days.Count == 5 && weekdays.All(d => days.Contains(d))) return "周一至周五";
            var weekend = new[] { 6, 0 };
            if (days.Count == 2 && weekend.All(d => days.Contains(d))) return "周六、周日";

            var order = new[] { 1, 2, 3, 4, 5, 6, 0 };
            var labels = new Dictionary<int, string>
            {
                { 1, "周一" }, { 2, "周二" }, { 3, "周三" }, { 4, "周四" },
                { 5, "周五" }, { 6, "周六" }, { 0, "周日" }
            };
            var picked = order.Where(d => days.Contains(d)).Select(d => labels[d]).ToList();
            return picked.Count > 0 ? string.Join("、", picked) : "未选日期";
        }

        public DateTime? GetNextRunTime(DateTime now)
        {
            if (!Enabled) return null;
            var times = GetParsedTimes();
            if (times.Count == 0) return null;

            if (IsOnce)
            {
                DateTime dt;
                if (!DateTime.TryParse(OnceDate, out dt)) return null;
                foreach (var ts in times)
                {
                    var candidate = dt.Date.Add(ts);
                    if (candidate > now) return candidate;
                }
                return null;
            }

            var days = DaysOfWeek ?? new List<int>();
            if (days.Count == 0) return null;
            for (int offset = 0; offset <= 7; offset++)
            {
                var day = now.Date.AddDays(offset);
                int dow = (int)day.DayOfWeek;
                if (!days.Contains(dow)) continue;
                foreach (var ts in times)
                {
                    var candidate = day.Add(ts);
                    if (candidate > now) return candidate;
                }
            }
            return null;
        }
    }

    internal static class ScheduleHelper
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static List<TimeSpan> ParseTimes(string text)
        {
            var result = new List<TimeSpan>();
            if (string.IsNullOrWhiteSpace(text)) return result;
            var parts = text.Split(new[] { ',', '，', ';', '；', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var raw in parts)
            {
                var m = Regex.Match(raw.Trim(), @"^(\d{1,2}):(\d{2})(?::(\d{2}))?$");
                if (!m.Success) continue;
                int hh = int.Parse(m.Groups[1].Value);
                int mm = int.Parse(m.Groups[2].Value);
                if (hh >= 0 && hh <= 23 && mm >= 0 && mm <= 59)
                {
                    var ts = new TimeSpan(hh, mm, 0);
                    if (!result.Contains(ts)) result.Add(ts);
                }
            }
            result.Sort();
            return result;
        }

        public static List<PushTask> LoadTasks(BotConfig defaultCfg)
        {
            List<PushTask> list = null;
            try
            {
                if (File.Exists(AppPaths.TasksPath))
                {
                    string json = File.ReadAllText(AppPaths.TasksPath, Encoding.UTF8);
                    list = Json.Deserialize<List<PushTask>>(json);
                }
            }
            catch { }

            if (list == null)
            {
                bool readyByDefault = !string.IsNullOrWhiteSpace(defaultCfg.WecomWebhookUrl) && !string.IsNullOrWhiteSpace(defaultCfg.ViewUrl);
                list = new List<PushTask>
                {
                    new PushTask
                    {
                        Name = "工作日早报",
                        Enabled = readyByDefault,
                        WebhookUrl = defaultCfg.WecomWebhookUrl ?? "",
                        ViewUrl = defaultCfg.ViewUrl ?? "",
                        IsOnce = false,
                        DaysOfWeek = new List<int> { 1, 2, 3, 4, 5 },
                        TimesText = "10:00"
                    },
                    new PushTask
                    {
                        Name = "工作日晚报",
                        Enabled = readyByDefault,
                        WebhookUrl = defaultCfg.WecomWebhookUrl ?? "",
                        ViewUrl = defaultCfg.ViewUrl ?? "",
                        IsOnce = false,
                        DaysOfWeek = new List<int> { 1, 2, 3, 4, 5 },
                        TimesText = "18:00"
                    }
                };
            }
            else
            {
                // 平滑迁移旧版 tasks.json（自动继承原全局 Webhook 和 ViewUrl）
                bool migrated = false;
                foreach (var t in list)
                {
                    if (string.IsNullOrWhiteSpace(t.WebhookUrl) && !string.IsNullOrWhiteSpace(defaultCfg.WecomWebhookUrl))
                    {
                        t.WebhookUrl = defaultCfg.WecomWebhookUrl;
                        migrated = true;
                    }
                    if (string.IsNullOrWhiteSpace(t.ViewUrl) && !string.IsNullOrWhiteSpace(defaultCfg.ViewUrl))
                    {
                        t.ViewUrl = defaultCfg.ViewUrl;
                        migrated = true;
                    }
                }
                if (migrated) SaveTasks(list);
            }

            return list;
        }

        public static void SaveTasks(List<PushTask> tasks)
        {
            string json = Json.Serialize(tasks ?? new List<PushTask>());
            File.WriteAllText(AppPaths.TasksPath, json, new UTF8Encoding(false));
        }
    }

    internal class OnesViewItem
    {
        public string UUID;
        public string Name;
        public string Url;
        public bool HasConditions;
    }

    internal class OnesTask
    {
        public string UUID;
        public string Number;
        public string Name;
        public string StatusName;
        public string StatusCategory;
        public string AssigneeName;
        public string ProjectUUID;
        public long? PlanStartDate;
        public long? PlanEndDate;
        public long? Deadline;
    }

    internal class ViewFetchResult
    {
        public string ViewName;
        public List<OnesTask> Tasks;
    }

    internal class OnesClient
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 50 * 1024 * 1024 };

        private static readonly Dictionary<string, string> FieldMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "field001", "name" }, { "field002", "number" }, { "field003", "owner" },
            { "field004", "assign" }, { "field005", "status" }, { "field006", "project" },
            { "field007", "issueType" }, { "field008", "watchers" }, { "field009", "createTime" },
            { "field010", "updateTime" }, { "field011", "subIssueType" }, { "field012", "priority" },
            { "field013", "deadline" }, { "field014", "severityLevel" }, { "field015", "relatedCount" },
            { "field016", "desc" }, { "field017", "sprint" }, { "field018", "estimatedHours" },
            { "field019", "totalEstimatedHours" }, { "field020", "remainingManhour" }, { "field021", "parent" },
            { "field024", "statusCategory" }, { "field027", "planStartDate" }, { "field028", "planEndDate" },
            { "field029", "progress" }, { "field030", "publishVersion" }, { "field031", "product" },
            { "field032", "productModule" }, { "field033", "projectModule" }
        };

        private readonly BotConfig _cfg;
        private string _token;
        private string _userUUID;

        public OnesClient(BotConfig cfg) { _cfg = cfg; }

        public async Task LoginAsync()
        {
            if (string.IsNullOrWhiteSpace(_cfg.BaseUrl))
                throw new Exception("请先填写 ONES 服务地址（例如 https://ones.example.com）。");
            if (string.IsNullOrWhiteSpace(_cfg.Email) || string.IsNullOrWhiteSpace(_cfg.Password))
                throw new Exception("请先填写 ONES 登录邮箱和密码。");

            var body = Json.Serialize(new Dictionary<string, object>
            {
                { "email", _cfg.Email },
                { "password", _cfg.Password }
            });

            var req = new HttpRequestMessage(HttpMethod.Post, _cfg.BaseUrl + "/project/api/project/auth/login");
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            var res = await Http.SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode)
                throw new Exception(string.Format("ONES 登录失败 ({0}): {1}", (int)res.StatusCode, text));

            var data = Json.DeserializeObject(text) as Dictionary<string, object>;
            var user = (data != null && data.ContainsKey("user") ? data["user"] as Dictionary<string, object> : data) ?? new Dictionary<string, object>();
            _token = GetStr(user, "token");
            _userUUID = GetStr(user, "uuid");
            if (string.IsNullOrEmpty(_token) || string.IsNullOrEmpty(_userUUID))
                throw new Exception("ONES 登录返回缺少 token 或 uuid。");

            if (string.IsNullOrWhiteSpace(_cfg.TeamUUID))
            {
                object[] teams = null;
                if (user.ContainsKey("teams")) teams = user["teams"] as object[];
                if (teams == null && data != null && data.ContainsKey("teams")) teams = data["teams"] as object[];
                if (teams != null && teams.Length > 0)
                {
                    var firstTeam = teams[0] as Dictionary<string, object>;
                    string detectedTeam = GetStr(firstTeam, "uuid");
                    if (!string.IsNullOrEmpty(detectedTeam))
                    {
                        _cfg.TeamUUID = detectedTeam;
                    }
                }
            }
        }

        private async Task EnsureTeamReadyAsync()
        {
            if (string.IsNullOrEmpty(_token)) await LoginAsync();
            if (string.IsNullOrWhiteSpace(_cfg.TeamUUID))
                throw new Exception("未能自动识别 ONES Team UUID，请在「ONES 服务地址」或任务「视图链接」中粘贴包含 /team/{TeamUUID} 的完整链接。");
        }

        private async Task<Dictionary<string, object>> RequestJsonAsync(HttpMethod method, string path, object payload = null)
        {
            if (string.IsNullOrEmpty(_token)) await LoginAsync();

            Func<Task<HttpResponseMessage>> sendOnce = async () =>
            {
                var req = new HttpRequestMessage(method, _cfg.BaseUrl + path);
                req.Headers.Add("Ones-User-Id", _userUUID);
                req.Headers.Add("Ones-Auth-Token", _token);
                if (payload != null)
                    req.Content = new StringContent(Json.Serialize(payload), Encoding.UTF8, "application/json");
                return await Http.SendAsync(req);
            };

            var res = await sendOnce();
            if ((int)res.StatusCode == 401)
            {
                _token = null;
                await LoginAsync();
                res = await sendOnce();
            }

            var text = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode)
                throw new Exception(string.Format("ONES 接口失败 ({0}): {1}", (int)res.StatusCode, text));

            return Json.DeserializeObject(text) as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        public async Task<List<OnesViewItem>> ListViewsAsync()
        {
            await EnsureTeamReadyAsync();
            var data = await RequestJsonAsync(HttpMethod.Get, "/project/api/project/team/" + _cfg.TeamUUID + "/user_filter_views");
            var rawViews = data.ContainsKey("views") ? data["views"] as object[] : null;
            var list = new List<OnesViewItem>();
            if (rawViews == null) return list;

            foreach (var obj in rawViews)
            {
                var v = obj as Dictionary<string, object>;
                if (v == null) continue;
                string uuid = GetStr(v, "uuid");
                string name = GetStr(v, "name");
                if (string.IsNullOrEmpty(name)) name = uuid;
                var filterGroup = ExtractFilterGroup(v);
                list.Add(new OnesViewItem
                {
                    UUID = uuid,
                    Name = name,
                    Url = string.Format("{0}/project/#/workspace/team/{1}/filter/view/{2}", _cfg.BaseUrl, _cfg.TeamUUID, uuid),
                    HasConditions = filterGroup.Count > 0
                });
            }
            return list;
        }

        public async Task<ViewFetchResult> FetchViewTasksAsync()
        {
            await EnsureTeamReadyAsync();
            var data = await RequestJsonAsync(HttpMethod.Get, "/project/api/project/team/" + _cfg.TeamUUID + "/user_filter_views");
            var rawViews = data.ContainsKey("views") ? data["views"] as object[] : null;
            Dictionary<string, object> targetView = null;
            if (rawViews != null)
            {
                foreach (var obj in rawViews)
                {
                    var v = obj as Dictionary<string, object>;
                    if (v != null && GetStr(v, "uuid") == _cfg.ViewUUID)
                    {
                        targetView = v;
                        break;
                    }
                }
            }

            if (targetView == null)
                throw new Exception("在当前账号的筛选器视图列表中未找到视图 " + _cfg.ViewUUID + "。");

            string viewName = GetStr(targetView, "name");
            if (string.IsNullOrEmpty(viewName)) viewName = "ONES 视图 (" + _cfg.ViewUUID + ")";

            var filterGroup = ExtractFilterGroup(targetView);
            if (filterGroup.Count == 0)
            {
                throw new Exception(string.Format(
                    "已读取到视图「{0}」({1})，但该视图目前在 ONES 中尚未保存任何有效筛选条件。请先在 ONES 网页中设置筛选条件并点击「保存」。",
                    viewName, _cfg.ViewUUID
                ));
            }

            var orderBy = ConvertSort(targetView.ContainsKey("sort") ? targetView["sort"] as object[] : null);
            const string gql = @"
                query QueryTasks($filterGroup: [Filter], $orderBy: OrderBy, $limit: Int) {
                    tasks(filterGroup: $filterGroup, orderBy: $orderBy, limit: $limit) {
                        uuid
                        number
                        name
                        status { name }
                        statusCategory
                        assign { name }
                        project { uuid }
                        planStartDate
                        planEndDate
                        deadline
                    }
                }";

            var gqlRes = await RequestJsonAsync(
                HttpMethod.Post,
                "/project/api/project/team/" + _cfg.TeamUUID + "/items/graphql",
                new Dictionary<string, object>
                {
                    { "query", gql },
                    { "variables", new Dictionary<string, object>
                        {
                            { "filterGroup", filterGroup },
                            { "orderBy", orderBy },
                            { "limit", 500 }
                        }
                    }
                }
            );

            if (gqlRes.ContainsKey("errors") && gqlRes["errors"] != null)
                throw new Exception("ONES GraphQL 查询报错: " + Json.Serialize(gqlRes["errors"]));

            var dataNode = gqlRes.ContainsKey("data") ? gqlRes["data"] as Dictionary<string, object> : null;
            var rawTasks = dataNode != null && dataNode.ContainsKey("tasks") ? dataNode["tasks"] as object[] : null;
            var tasks = new List<OnesTask>();

            if (rawTasks != null)
            {
                foreach (var obj in rawTasks)
                {
                    var t = obj as Dictionary<string, object>;
                    if (t == null) continue;
                    var assign = t.ContainsKey("assign") ? t["assign"] as Dictionary<string, object> : null;
                    var statusObj = t.ContainsKey("status") ? t["status"] as Dictionary<string, object> : null;
                    var projObj = t.ContainsKey("project") ? t["project"] as Dictionary<string, object> : null;
                    tasks.Add(new OnesTask
                    {
                        UUID = GetStr(t, "uuid"),
                        Number = GetStr(t, "number"),
                        Name = GetStr(t, "name"),
                        StatusName = statusObj != null ? GetStr(statusObj, "name") : "",
                        StatusCategory = GetStr(t, "statusCategory"),
                        AssigneeName = assign != null ? GetStr(assign, "name") : "",
                        ProjectUUID = projObj != null ? GetStr(projObj, "uuid") : "",
                        PlanStartDate = GetLong(t, "planStartDate"),
                        PlanEndDate = GetLong(t, "planEndDate"),
                        Deadline = GetLong(t, "deadline")
                    });
                }
            }

            return new ViewFetchResult { ViewName = viewName, Tasks = tasks };
        }

        private static string MapFieldUUID(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            string clean = raw.StartsWith("field_values.") ? raw.Substring("field_values.".Length) : raw;
            string mapped;
            if (FieldMap.TryGetValue(clean, out mapped)) return mapped;
            return clean.StartsWith("_") ? clean : "_" + clean;
        }

        private static List<Dictionary<string, object>> ExtractFilterGroup(Dictionary<string, object> view)
        {
            var result = new List<Dictionary<string, object>>();
            if (view == null || !view.ContainsKey("condition")) return result;
            var condObj = view["condition"] as Dictionary<string, object>;
            if (condObj == null || !condObj.ContainsKey("condition_groups")) return result;
            var groups = condObj["condition_groups"] as object[];
            if (groups == null) return result;

            foreach (var gObj in groups)
            {
                var group = gObj as object[];
                if (group == null) continue;
                var filter = new Dictionary<string, object>();

                foreach (var cObj in group)
                {
                    var cond = cObj as Dictionary<string, object>;
                    if (cond == null) continue;
                    string fieldUUID = GetStr(cond, "field_uuid");
                    string gqlField = MapFieldUUID(fieldUUID);
                    if (string.IsNullOrEmpty(gqlField)) continue;

                    var op = cond.ContainsKey("operate") ? cond["operate"] as Dictionary<string, object> : null;
                    string opId = op != null ? GetStr(op, "operate_id") : "";
                    string predicate = op != null ? GetStr(op, "predicate") : "";
                    bool negative = op != null && op.ContainsKey("negative") && Convert.ToBoolean(op["negative"]);
                    object val = cond.ContainsKey("value") ? cond["value"] : null;

                    if (opId == "empty" || opId == "isEmpty" || predicate == "empty") { filter[gqlField + "_in"] = new[] { "" }; continue; }
                    if (opId == "notEmpty" || opId == "isNotEmpty" || predicate == "not_empty") { filter[gqlField + "_notIn"] = new[] { "" }; continue; }

                    if (val == null) continue;
                    var strVal = val as string;
                    if (strVal != null && string.IsNullOrEmpty(strVal)) continue;
                    var arrVal = val as object[];
                    if (arrVal != null && arrVal.Length == 0) continue;

                    if (predicate == "match" || opId == "match" || opId == "contain")
                    {
                        string text = arrVal != null ? Convert.ToString(arrVal[0]) : Convert.ToString(val);
                        filter[gqlField + (negative ? "_notMatch" : "_match")] = text;
                    }
                    else if (predicate == "in" || opId == "include" || opId == "exclude" || opId == "in")
                    {
                        object[] listVal = arrVal ?? new[] { val };
                        filter[gqlField + (negative || opId == "exclude" ? "_notIn" : "_in")] = listVal;
                    }
                    else if (predicate == "equal" || opId == "equal")
                    {
                        if (arrVal != null) filter[gqlField + (negative ? "_notIn" : "_in")] = arrVal;
                        else filter[gqlField + (negative ? "_notEqual" : "_equal")] = val;
                    }
                    else if (predicate == "date_range" || predicate == "range" || opId.StartsWith("range"))
                    {
                        if (val is Dictionary<string, object>) filter[gqlField + "_range"] = val;
                        else
                        {
                            string opType = op != null ? GetStr(op, "type") : "";
                            var rangeObj = new Dictionary<string, object>();
                            if (opType == "gte" || opId == "rangeGte") rangeObj["gte"] = val;
                            else if (opType == "lte" || opId == "rangeLte") rangeObj["lte"] = val;
                            else if (opType == "gt") rangeObj["gt"] = val;
                            else if (opType == "lt") rangeObj["lt"] = val;
                            else rangeObj["equal"] = val;
                            filter[gqlField + "_range"] = rangeObj;
                        }
                    }
                    else
                    {
                        if (arrVal != null) filter[gqlField + (negative ? "_notIn" : "_in")] = arrVal;
                        else filter[gqlField + "_equal"] = val;
                    }
                }

                if (filter.Count > 0) result.Add(filter);
            }
            return result;
        }

        private static Dictionary<string, object> ConvertSort(object[] sortList)
        {
            var orderBy = new Dictionary<string, object>();
            if (sortList != null)
            {
                foreach (var item in sortList)
                {
                    var dict = item as Dictionary<string, object>;
                    if (dict == null) continue;
                    foreach (var kv in dict)
                    {
                        string gqlField = MapFieldUUID(kv.Key);
                        if (string.IsNullOrEmpty(gqlField)) continue;
                        var spec = kv.Value as Dictionary<string, object>;
                        string dir = spec != null ? GetStr(spec, "order") : Convert.ToString(kv.Value);
                        orderBy[gqlField] = string.Equals(dir, "asc", StringComparison.OrdinalIgnoreCase) ? "ASC" : "DESC";
                    }
                }
            }
            if (orderBy.Count == 0) orderBy["createTime"] = "DESC";
            return orderBy;
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return "";
            return Convert.ToString(d[key]);
        }

        private static long? GetLong(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return null;
            try
            {
                long v = Convert.ToInt64(d[key]);
                return v > 0 ? (long?)v : null;
            }
            catch { return null; }
        }
    }

    internal static class Formatter
    {
        private const int MaxWecomBytes = 3900;

        private class PersonStat
        {
            public string Name;
            public int Remaining;
            public int Overdue;
            public int Unscheduled;
        }

        private static string FormatMetric(int val, bool warn = false)
        {
            if (val <= 0) return "<font color=\"comment\">0</font>";
            if (warn) return string.Format("<font color=\"warning\">**{0}**</font>", val);
            return string.Format("**{0}**", val);
        }

        private static string EscapeMd(string s)
        {
            return (s ?? "").Replace("\r", " ").Replace("\n", " ").Replace("[", "【").Replace("]", "】").Trim();
        }

        public static List<string> FormatSummaryMessages(BotConfig cfg, string viewName, List<OnesTask> tasks)
        {
            string title = !string.IsNullOrWhiteSpace(cfg.ReportTitle) ? cfg.ReportTitle : viewName;
            long nowMs = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;

            var map = new Dictionary<string, PersonStat>(StringComparer.Ordinal);
            int totalRem = 0, totalOver = 0, totalUnsched = 0;

            foreach (var t in tasks)
            {
                if (string.Equals(t.StatusCategory, "done", StringComparison.OrdinalIgnoreCase)) continue;
                string name = string.IsNullOrWhiteSpace(t.AssigneeName) ? "未指派" : t.AssigneeName;
                PersonStat st;
                if (!map.TryGetValue(name, out st))
                {
                    st = new PersonStat { Name = name };
                    map[name] = st;
                }
                st.Remaining++;
                totalRem++;

                long? due = t.Deadline ?? t.PlanEndDate;
                if (due.HasValue)
                {
                    long dueMs = due.Value > 1000000000000L ? due.Value : due.Value * 1000L;
                    if (dueMs < nowMs)
                    {
                        st.Overdue++;
                        totalOver++;
                    }
                }

                if (!t.PlanStartDate.HasValue || !t.PlanEndDate.HasValue)
                {
                    st.Unscheduled++;
                    totalUnsched++;
                }
            }

            var rows = map.Values
                .OrderByDescending(x => x.Remaining)
                .ThenByDescending(x => x.Overdue)
                .ThenByDescending(x => x.Unscheduled)
                .ThenBy(x => x.Name, StringComparer.CurrentCulture)
                .ToList();

            var header = string.Join("\n", new[]
            {
                "### 📊 " + EscapeMd(title),
                "> 更新时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                string.Format("> 合计：剩余 {0} ｜ 逾期 {1} ｜ 未排期 {2}",
                    FormatMetric(totalRem), FormatMetric(totalOver, true), FormatMetric(totalUnsched)),
                ""
            });

            string footer = string.Format("\n🔗 [查看 ONES 原视图]({0})", cfg.ViewUrl);

            if (rows.Count == 0)
                return new List<string> { header + "当前视图暂无未完成工作项。" + footer };

            var lines = rows.Select(r => string.Format(
                "- **{0}**：剩余 {1} ｜ 逾期 {2} ｜ 未排期 {3}",
                EscapeMd(r.Name), FormatMetric(r.Remaining), FormatMetric(r.Overdue, true), FormatMetric(r.Unscheduled)
            )).ToList();

            var messages = new List<string>();
            string current = header;
            for (int i = 0; i < lines.Count; i++)
            {
                bool isLast = (i == lines.Count - 1);
                string candidate = current + "\n" + lines[i];
                if (Encoding.UTF8.GetByteCount(candidate + (isLast ? footer : "")) > MaxWecomBytes)
                {
                    messages.Add(current);
                    current = "### 📊 " + EscapeMd(title) + "（续）\n" + lines[i];
                }
                else
                {
                    current = candidate;
                }
            }
            messages.Add(current + footer);
            return messages;
        }

        private static string FormatShortDate(long? ts)
        {
            if (!ts.HasValue) return "";
            long ms = ts.Value > 1000000000000L ? ts.Value : ts.Value * 1000L;
            var dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime();
            return dt.Year == DateTime.Now.Year ? dt.ToString("MM-dd") : dt.ToString("yyyy-MM-dd");
        }

        private static string BuildTaskUrl(BotConfig cfg, OnesTask t)
        {
            if (!string.IsNullOrEmpty(t.ProjectUUID) && !string.IsNullOrEmpty(t.UUID))
            {
                return string.Format("{0}/project/#/team/{1}/project/{2}/task/{3}", cfg.BaseUrl, cfg.TeamUUID, t.ProjectUUID, t.UUID);
            }
            return cfg.ViewUrl;
        }

        /// <summary>
        /// 拉平展示每条未完成 ONES 工作项，按人员分组，列出计划开始/计划结束时间
        /// </summary>
        public static List<string> FormatGroupedScheduleMessages(BotConfig cfg, string viewName, List<OnesTask> tasks, bool onlyUnscheduled)
        {
            string baseTitle = !string.IsNullOrWhiteSpace(cfg.ReportTitle) ? cfg.ReportTitle : viewName;
            string title = baseTitle + (onlyUnscheduled ? "（未排期明细）" : "（排期明细）");

            var active = tasks.Where(t => !string.Equals(t.StatusCategory, "done", StringComparison.OrdinalIgnoreCase)).ToList();
            int totalAll = active.Count;
            int totalUnsched = active.Count(t => !t.PlanStartDate.HasValue || !t.PlanEndDate.HasValue);

            var filtered = onlyUnscheduled
                ? active.Where(t => !t.PlanStartDate.HasValue || !t.PlanEndDate.HasValue).ToList()
                : active;

            var groups = filtered
                .GroupBy(t => string.IsNullOrWhiteSpace(t.AssigneeName) ? "未指派" : t.AssigneeName)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.CurrentCulture)
                .ToList();

            var header = string.Join("\n", new[]
            {
                "### 📅 " + EscapeMd(title),
                "> 更新时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                string.Format("> 共 **{0}** 项（未排期 {1} 项）", totalAll, FormatMetric(totalUnsched, totalUnsched > 0)),
                ""
            });

            string footer = string.Format("\n🔗 [查看 ONES 原视图]({0})", cfg.ViewUrl);

            if (groups.Count == 0)
            {
                return new List<string> { header + (onlyUnscheduled ? "太棒了！当前视图所有工作项均已排期。" : "当前视图暂无未完成工作项。") + footer };
            }

            // 将每个人的分组展开为行块，支持安全跨片续接人名
            var messages = new List<string>();
            string current = header;

            for (int gIdx = 0; gIdx < groups.Count; gIdx++)
            {
                var g = groups[gIdx];
                var items = g.OrderBy(t => t.PlanStartDate.HasValue && t.PlanEndDate.HasValue ? 1 : 0)
                             .ThenBy(t => t.PlanStartDate ?? long.MaxValue)
                             .ToList();
                int personUnsched = items.Count(t => !t.PlanStartDate.HasValue || !t.PlanEndDate.HasValue);
                string groupHead = string.Format("\n**{0}**（{1} 项{2}）",
                    EscapeMd(g.Key),
                    items.Count,
                    personUnsched > 0 ? string.Format("｜未排期 {0}", personUnsched) : "");

                // 如果连人名头都放不下，先切一片
                if (Encoding.UTF8.GetByteCount(current + groupHead) > MaxWecomBytes - 160)
                {
                    messages.Add(current);
                    current = "### 📅 " + EscapeMd(title) + "（续）" + groupHead;
                }
                else
                {
                    current += groupHead;
                }

                for (int i = 0; i < items.Count; i++)
                {
                    var t = items[i];
                    string num = !string.IsNullOrEmpty(t.Number) ? "#" + t.Number + " " : "";
                    string name = EscapeMd(t.Name);
                    if (name.Length > 34) name = name.Substring(0, 34) + "...";
                    string link = BuildTaskUrl(cfg, t);
                    string sDate = FormatShortDate(t.PlanStartDate);
                    string eDate = FormatShortDate(t.PlanEndDate);

                    string planText;
                    if (!string.IsNullOrEmpty(sDate) && !string.IsNullOrEmpty(eDate))
                    {
                        planText = string.Format("<font color=\"comment\">排期 {0} ~ {1}</font>", sDate, eDate);
                    }
                    else if (!string.IsNullOrEmpty(sDate) || !string.IsNullOrEmpty(eDate))
                    {
                        planText = string.Format("<font color=\"warning\">排期 {0} ~ {1}</font>",
                            string.IsNullOrEmpty(sDate) ? "未填" : sDate,
                            string.IsNullOrEmpty(eDate) ? "未填" : eDate);
                    }
                    else
                    {
                        planText = "<font color=\"warning\">未排期</font>";
                    }

                    string line = string.Format("\n- [{0}{1}]({2}) ｜ {3}", num, name, link, planText);
                    bool isVeryLast = (gIdx == groups.Count - 1 && i == items.Count - 1);
                    if (Encoding.UTF8.GetByteCount(current + line + (isVeryLast ? footer : "")) > MaxWecomBytes)
                    {
                        messages.Add(current);
                        current = string.Format("### 📅 {0}（续）\n**{1}（续）**{2}", EscapeMd(title), EscapeMd(g.Key), line);
                    }
                    else
                    {
                        current += line;
                    }
                }
            }

            messages.Add(current + footer);
            return messages;
        }
    }

    internal static class WecomSender
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static async Task SendMarkdownAsync(string webhookUrl, string content)
        {
            if (string.IsNullOrWhiteSpace(webhookUrl))
                throw new Exception("请先填写企业微信 Webhook 地址。");

            var body = Json.Serialize(new Dictionary<string, object>
            {
                { "msgtype", "markdown" },
                { "markdown", new Dictionary<string, object> { { "content", content } } }
            });

            var res = await Http.PostAsync(webhookUrl, new StringContent(body, Encoding.UTF8, "application/json"));
            var text = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode)
                throw new Exception(string.Format("企业微信 Webhook HTTP 失败 ({0}): {1}", (int)res.StatusCode, text));

            var data = Json.DeserializeObject(text) as Dictionary<string, object>;
            int errcode = data != null && data.ContainsKey("errcode") ? Convert.ToInt32(data["errcode"]) : -1;
            if (errcode != 0)
            {
                string errmsg = data != null && data.ContainsKey("errmsg") ? Convert.ToString(data["errmsg"]) : text;
                throw new Exception(string.Format("企业微信 Webhook 返回错误 ({0}): {1}", errcode, errmsg));
            }
        }

        public static async Task SendTextAsync(string webhookUrl, string content, bool mentionAll = false)
        {
            if (string.IsNullOrWhiteSpace(webhookUrl))
                throw new Exception("请先填写企业微信 Webhook 地址。");

            var textObj = new Dictionary<string, object> { { "content", content } };
            if (mentionAll)
            {
                textObj["mentioned_list"] = new[] { "@all" };
            }

            var body = Json.Serialize(new Dictionary<string, object>
            {
                { "msgtype", "text" },
                { "text", textObj }
            });

            var res = await Http.PostAsync(webhookUrl, new StringContent(body, Encoding.UTF8, "application/json"));
            var text = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode)
                throw new Exception(string.Format("企业微信 Webhook HTTP 失败 ({0}): {1}", (int)res.StatusCode, text));

            var data = Json.DeserializeObject(text) as Dictionary<string, object>;
            int errcode = data != null && data.ContainsKey("errcode") ? Convert.ToInt32(data["errcode"]) : -1;
            if (errcode != 0)
            {
                string errmsg = data != null && data.ContainsKey("errmsg") ? Convert.ToString(data["errmsg"]) : text;
                throw new Exception(string.Format("企业微信 Webhook 返回错误 ({0}): {1}", errcode, errmsg));
            }
        }

        public static async Task SendMessagesAsync(string webhookUrl, List<string> messages)
        {
            for (int i = 0; i < messages.Count; i++)
            {
                await SendMarkdownAsync(webhookUrl, messages[i]);
                if (i < messages.Count - 1) await Task.Delay(500);
            }
        }

        public static async Task SendTestAsync(BotConfig cfg)
        {
            string viewLine = !string.IsNullOrWhiteSpace(cfg.ViewUrl)
                ? string.Format("> 目标视图：[点击打开]({0})", cfg.ViewUrl)
                : "";
            var lines = new List<string>
            {
                "### ✅ 企业微信定时推送机器人测试消息",
                "> 发送时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
            if (!string.IsNullOrEmpty(viewLine)) lines.Add(viewLine);
            lines.Add("");
            lines.Add("如果你看到这条消息，说明企业微信「消息推送」Webhook 配置成功！");
            await SendMarkdownAsync(cfg.WecomWebhookUrl, string.Join("\n", lines));
        }

        public static string BuildCustomPayloadPreview(PushTask task)
        {
            string body = (task.CustomContent ?? "").Trim();
            string link = (task.CustomLink ?? "").Trim();
            if (task.MentionAll)
            {
                return string.IsNullOrEmpty(link) ? body : (body + "\n" + link);
            }
            if (string.IsNullOrEmpty(link)) return body;
            return body + string.Format("\n\n🔗 [点击打开链接]({0})", link);
        }

        public static async Task SendCustomTaskAsync(PushTask task)
        {
            string payload = BuildCustomPayloadPreview(task);
            if (task.MentionAll)
            {
                await SendTextAsync(task.WebhookUrl, payload, true);
            }
            else
            {
                await SendMarkdownAsync(task.WebhookUrl, payload);
            }
        }
    }

    // ─── 新增 / 编辑推送任务弹窗（支持 ONES 视图汇总 / 自定义消息）──────────
    internal class TaskEditorDialog : Form
    {
        private readonly Func<Task<List<OnesViewItem>>> _refreshViewsFunc;
        private List<OnesViewItem> _views;
        private bool _suppressViewChange;

        private TextBox _txtName;
        private RadioButton _rbTypeOnes;
        private RadioButton _rbTypeOnesDetail;
        private RadioButton _rbTypeCustom;
        private TextBox _txtWebhook;
        private Button _btnTestWebhook;

        // ONES 视图配置面板
        private Panel _pnlOnes;
        private ComboBox _cmbViews;
        private Button _btnRefreshViews;
        private TextBox _txtViewUrl;
        private CheckBox _chkOnlyUnscheduled;

        // 自定义消息配置面板
        private Panel _pnlCustom;
        private TextBox _txtCustomContent;
        private TextBox _txtCustomLink;
        private CheckBox _chkMentionAll;

        private RadioButton _rbRepeat;
        private RadioButton _rbOnce;
        private Panel _pnlWeekdays;
        private Panel _pnlOnceDate;
        private DateTimePicker _dtpOnceDate;
        private readonly Dictionary<int, CheckBox> _dayChecks = new Dictionary<int, CheckBox>();
        private TextBox _txtTimes;

        public PushTask ResultTask { get; private set; }

        public TaskEditorDialog(List<OnesViewItem> views, Func<Task<List<OnesViewItem>>> refreshViewsFunc, PushTask existing = null)
        {
            _views = views ?? new List<OnesViewItem>();
            _refreshViewsFunc = refreshViewsFunc;

            bool isEdit = existing != null;
            ResultTask = existing != null
                ? new PushTask
                {
                    Id = existing.Id,
                    Name = existing.Name,
                    Enabled = existing.Enabled,
                    TaskType = string.IsNullOrWhiteSpace(existing.TaskType) ? "ones" : existing.TaskType,
                    WebhookUrl = existing.WebhookUrl ?? "",
                    ViewUrl = existing.ViewUrl ?? "",
                    ViewName = existing.ViewName ?? "",
                    OnlyUnscheduled = existing.OnlyUnscheduled,
                    CustomContent = existing.CustomContent ?? "",
                    CustomLink = existing.CustomLink ?? "",
                    MentionAll = existing.MentionAll,
                    IsOnce = existing.IsOnce,
                    OnceDate = existing.OnceDate,
                    DaysOfWeek = new List<int>(existing.DaysOfWeek ?? new List<int>()),
                    TimesText = existing.TimesText,
                    LastFiredSlot = existing.LastFiredSlot
                }
                : new PushTask();

            Text = isEdit ? "编辑推送任务" : "新增推送任务";
            try { Icon = Icon.ExtractAssociatedIcon(AppPaths.ExePath); } catch { }
            Size = new Size(580, 610);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9.5f);

            Controls.Add(new Label { Text = "任务名称：", Location = new Point(20, 14), Size = new Size(120, 22) });
            _txtName = new TextBox { Location = new Point(20, 38), Size = new Size(524, 26), Text = ResultTask.Name };
            Controls.Add(_txtName);

            Controls.Add(new Label { Text = "任务类型：", Location = new Point(20, 74), Size = new Size(80, 22) });
            var pnlTypeGroup = new Panel { Location = new Point(100, 70), Size = new Size(455, 28) };
            _rbTypeOnes = new RadioButton { Text = "ONES 人员汇总", Location = new Point(2, 2), Size = new Size(124, 24), Checked = !ResultTask.IsCustomMessage() && !ResultTask.IsOnesDetail() };
            _rbTypeOnesDetail = new RadioButton { Text = "ONES 排期明细(按人)", Location = new Point(130, 2), Size = new Size(166, 24), Checked = ResultTask.IsOnesDetail() };
            _rbTypeCustom = new RadioButton { Text = "自定义消息", Location = new Point(302, 2), Size = new Size(118, 24), Checked = ResultTask.IsCustomMessage() };
            _rbTypeOnes.CheckedChanged += (s, e) => ToggleTaskTypePanels();
            _rbTypeOnesDetail.CheckedChanged += (s, e) => ToggleTaskTypePanels();
            _rbTypeCustom.CheckedChanged += (s, e) => ToggleTaskTypePanels();
            pnlTypeGroup.Controls.Add(_rbTypeOnes);
            pnlTypeGroup.Controls.Add(_rbTypeOnesDetail);
            pnlTypeGroup.Controls.Add(_rbTypeCustom);
            Controls.Add(pnlTypeGroup);

            Controls.Add(new Label { Text = "企业微信 Webhook 地址：", Location = new Point(20, 104), Size = new Size(260, 22) });
            _txtWebhook = new TextBox { Location = new Point(20, 128), Size = new Size(414, 26), Text = ResultTask.WebhookUrl };
            Controls.Add(_txtWebhook);

            _btnTestWebhook = new Button { Text = "测试 Webhook", Location = new Point(442, 126), Size = new Size(102, 28) };
            _btnTestWebhook.Click += async (s, e) => await OnTestWebhookClickAsync();
            Controls.Add(_btnTestWebhook);

            // ─── ONES 视图配置面板 ────────────────────────────────────────────
            _pnlOnes = new Panel { Location = new Point(20, 162), Size = new Size(524, 162), BorderStyle = BorderStyle.FixedSingle };
            _pnlOnes.Controls.Add(new Label { Text = "快速选择 ONES 视图：", Location = new Point(12, 12), Size = new Size(260, 22) });
            _cmbViews = new ComboBox { Location = new Point(12, 38), Size = new Size(390, 26), DropDownStyle = ComboBoxStyle.DropDownList };
            _cmbViews.SelectedIndexChanged += OnViewSelected;
            _pnlOnes.Controls.Add(_cmbViews);

            _btnRefreshViews = new Button { Text = "刷新视图列表", Location = new Point(410, 36), Size = new Size(100, 28) };
            _btnRefreshViews.Click += async (s, e) => await OnRefreshViewsClickAsync();
            _pnlOnes.Controls.Add(_btnRefreshViews);

            _pnlOnes.Controls.Add(new Label { Text = "ONES 视图链接（下拉选择自动填入，也可手动粘贴）：", Location = new Point(12, 74), Size = new Size(498, 22) });
            _txtViewUrl = new TextBox { Location = new Point(12, 98), Size = new Size(498, 26), Text = ResultTask.ViewUrl };
            _pnlOnes.Controls.Add(_txtViewUrl);

            _chkOnlyUnscheduled = new CheckBox
            {
                Text = "仅展示未排期项（缺少计划开始或计划结束时间）",
                Location = new Point(12, 130),
                Size = new Size(498, 22),
                Checked = ResultTask.OnlyUnscheduled
            };
            _pnlOnes.Controls.Add(_chkOnlyUnscheduled);
            Controls.Add(_pnlOnes);

            // ─── 自定义消息配置面板 ───────────────────────────────────────────
            _pnlCustom = new Panel { Location = new Point(20, 162), Size = new Size(524, 162), BorderStyle = BorderStyle.FixedSingle };
            _pnlCustom.Controls.Add(new Label { Text = "消息正文（如：请大家填写周报）：", Location = new Point(12, 8), Size = new Size(300, 20) });
            _chkMentionAll = new CheckBox { Text = "推送时 @所有人", Location = new Point(386, 6), Size = new Size(126, 22), Checked = ResultTask.MentionAll };
            _pnlCustom.Controls.Add(_chkMentionAll);

            _txtCustomContent = new TextBox
            {
                Location = new Point(12, 30),
                Size = new Size(498, 66),
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                Text = ResultTask.CustomContent
            };
            _pnlCustom.Controls.Add(_txtCustomContent);

            _pnlCustom.Controls.Add(new Label { Text = "附带链接（可选，如周报链接）：", Location = new Point(12, 102), Size = new Size(300, 20) });
            _txtCustomLink = new TextBox { Location = new Point(12, 124), Size = new Size(498, 26), Text = ResultTask.CustomLink };
            _pnlCustom.Controls.Add(_txtCustomLink);
            Controls.Add(_pnlCustom);

            // ─── 推送频率与时间 ───────────────────────────────────────────────
            Controls.Add(new Label { Text = "推送频率：", Location = new Point(20, 336), Size = new Size(90, 22) });
            var pnlFreqGroup = new Panel { Location = new Point(110, 332), Size = new Size(430, 28) };
            _rbRepeat = new RadioButton { Text = "按周循环（多次）", Location = new Point(2, 2), Size = new Size(150, 24), Checked = !ResultTask.IsOnce };
            _rbOnce = new RadioButton { Text = "指定日期（仅一次）", Location = new Point(162, 2), Size = new Size(180, 24), Checked = ResultTask.IsOnce };
            _rbRepeat.CheckedChanged += (s, e) => ToggleModePanels();
            _rbOnce.CheckedChanged += (s, e) => ToggleModePanels();
            pnlFreqGroup.Controls.Add(_rbRepeat);
            pnlFreqGroup.Controls.Add(_rbOnce);
            Controls.Add(pnlFreqGroup);

            _pnlWeekdays = new Panel { Location = new Point(20, 364), Size = new Size(524, 72), BorderStyle = BorderStyle.FixedSingle };
            var dayDefs = new[]
            {
                new { Val = 1, Text = "周一" }, new { Val = 2, Text = "周二" }, new { Val = 3, Text = "周三" },
                new { Val = 4, Text = "周四" }, new { Val = 5, Text = "周五" }, new { Val = 6, Text = "周六" },
                new { Val = 0, Text = "周日" }
            };
            for (int i = 0; i < dayDefs.Length; i++)
            {
                var cb = new CheckBox
                {
                    Text = dayDefs[i].Text,
                    Location = new Point(12 + i * 71, 8),
                    Size = new Size(64, 22),
                    Checked = ResultTask.DaysOfWeek.Contains(dayDefs[i].Val)
                };
                _dayChecks[dayDefs[i].Val] = cb;
                _pnlWeekdays.Controls.Add(cb);
            }
            var btnWorkdays = new Button { Text = "仅工作日", Location = new Point(12, 38), Size = new Size(80, 24) };
            btnWorkdays.Click += (s, e) => SetDays(new[] { 1, 2, 3, 4, 5 });
            var btnAllDays = new Button { Text = "每天", Location = new Point(100, 38), Size = new Size(64, 24) };
            btnAllDays.Click += (s, e) => SetDays(new[] { 1, 2, 3, 4, 5, 6, 0 });
            var btnClearDays = new Button { Text = "清空", Location = new Point(172, 38), Size = new Size(64, 24) };
            btnClearDays.Click += (s, e) => SetDays(new int[0]);
            _pnlWeekdays.Controls.Add(btnWorkdays);
            _pnlWeekdays.Controls.Add(btnAllDays);
            _pnlWeekdays.Controls.Add(btnClearDays);
            Controls.Add(_pnlWeekdays);

            _pnlOnceDate = new Panel { Location = new Point(20, 364), Size = new Size(524, 72), BorderStyle = BorderStyle.FixedSingle };
            _pnlOnceDate.Controls.Add(new Label { Text = "选择推送日期：", Location = new Point(12, 22), Size = new Size(110, 22) });
            _dtpOnceDate = new DateTimePicker
            {
                Location = new Point(126, 18),
                Size = new Size(180, 26),
                Format = DateTimePickerFormat.Custom,
                CustomFormat = "yyyy-MM-dd"
            };
            DateTime parsedOnce;
            if (DateTime.TryParse(ResultTask.OnceDate, out parsedOnce)) _dtpOnceDate.Value = parsedOnce;
            _pnlOnceDate.Controls.Add(_dtpOnceDate);
            Controls.Add(_pnlOnceDate);

            Controls.Add(new Label { Text = "推送时间点（24小时制，多个时间用逗号分隔，如 10:00, 18:00）：", Location = new Point(20, 446), Size = new Size(524, 22) });
            _txtTimes = new TextBox { Location = new Point(20, 470), Size = new Size(524, 26), Text = ResultTask.TimesText };
            Controls.Add(_txtTimes);

            var btnOk = new Button
            {
                Text = "保存任务",
                Location = new Point(362, 514),
                Size = new Size(88, 34),
                BackColor = Color.FromArgb(24, 144, 255),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            btnOk.Click += OnConfirmClick;
            Controls.Add(btnOk);

            var btnCancel = new Button { Text = "取消", Location = new Point(460, 514), Size = new Size(84, 34), DialogResult = DialogResult.Cancel };
            Controls.Add(btnCancel);

            CancelButton = btnCancel;
            BindViewsCombo();
            ToggleTaskTypePanels();
            ToggleModePanels();
        }

        private void ToggleTaskTypePanels()
        {
            _pnlOnes.Visible = _rbTypeOnes.Checked || _rbTypeOnesDetail.Checked;
            _chkOnlyUnscheduled.Visible = _rbTypeOnesDetail.Checked;
            _pnlCustom.Visible = _rbTypeCustom.Checked;
        }

        private void BindViewsCombo()
        {
            _suppressViewChange = true;
            _cmbViews.Items.Clear();
            int selectedIdx = -1;
            string currentUrl = _txtViewUrl.Text.Trim();
            for (int i = 0; i < _views.Count; i++)
            {
                var v = _views[i];
                string tag = v.HasConditions ? "" : " [未保存筛选条件]";
                _cmbViews.Items.Add(string.Format("{0} ({1}){2}", v.Name, v.UUID, tag));
                if (!string.IsNullOrEmpty(currentUrl) && currentUrl.IndexOf(v.UUID, StringComparison.OrdinalIgnoreCase) >= 0)
                    selectedIdx = i;
            }
            if (selectedIdx >= 0) _cmbViews.SelectedIndex = selectedIdx;
            _suppressViewChange = false;
        }

        private void OnViewSelected(object sender, EventArgs e)
        {
            if (_suppressViewChange) return;
            int idx = _cmbViews.SelectedIndex;
            if (idx >= 0 && idx < _views.Count)
            {
                var v = _views[idx];
                _txtViewUrl.Text = v.Url;
                ResultTask.ViewName = v.Name;
            }
        }

        private async Task OnRefreshViewsClickAsync()
        {
            if (_refreshViewsFunc == null) return;
            _btnRefreshViews.Enabled = false;
            Cursor = Cursors.WaitCursor;
            try
            {
                var loaded = await _refreshViewsFunc();
                if (loaded != null)
                {
                    _views = loaded;
                    BindViewsCombo();
                }
            }
            finally
            {
                _btnRefreshViews.Enabled = true;
                Cursor = Cursors.Default;
            }
        }

        private async Task OnTestWebhookClickAsync()
        {
            string url = _txtWebhook.Text.Trim();
            if (string.IsNullOrEmpty(url))
            {
                MessageBox.Show("请先填写企业微信 Webhook 地址。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _btnTestWebhook.Enabled = false;
            Cursor = Cursors.WaitCursor;
            try
            {
                var tmp = new BotConfig { WecomWebhookUrl = url };
                tmp.ParseFromViewUrl(_txtViewUrl.Text.Trim());
                await WecomSender.SendTestAsync(tmp);
                MessageBox.Show("测试消息已发送到目标企业微信群！", "测试成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("测试失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _btnTestWebhook.Enabled = true;
                Cursor = Cursors.Default;
            }
        }

        private void SetDays(int[] days)
        {
            var set = new HashSet<int>(days);
            foreach (var kv in _dayChecks) kv.Value.Checked = set.Contains(kv.Key);
        }

        private void ToggleModePanels()
        {
            _pnlWeekdays.Visible = _rbRepeat.Checked;
            _pnlOnceDate.Visible = _rbOnce.Checked;
        }

        private void OnConfirmClick(object sender, EventArgs e)
        {
            string name = _txtName.Text.Trim();
            if (string.IsNullOrEmpty(name))
            {
                MessageBox.Show("请填写任务名称。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string webhook = _txtWebhook.Text.Trim();
            if (string.IsNullOrEmpty(webhook))
            {
                MessageBox.Show("请填写该任务的企业微信 Webhook 地址。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool isCustom = _rbTypeCustom.Checked;
            string viewUrl = _txtViewUrl.Text.Trim();
            string customContent = _txtCustomContent.Text.Trim();
            string customLink = _txtCustomLink.Text.Trim();

            if (isCustom)
            {
                if (string.IsNullOrEmpty(customContent))
                {
                    MessageBox.Show("请填写要发送的消息正文。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            else
            {
                if (string.IsNullOrEmpty(viewUrl))
                {
                    MessageBox.Show("请选择或填写目标 ONES 视图链接。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

            var times = ScheduleHelper.ParseTimes(_txtTimes.Text);
            if (times.Count == 0)
            {
                MessageBox.Show("请填写有效的时间点（24小时制），例如 10:00 或 10:00, 18:00。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var pickedDays = _dayChecks.Where(kv => kv.Value.Checked).Select(kv => kv.Key).ToList();
            if (_rbRepeat.Checked && pickedDays.Count == 0)
            {
                MessageBox.Show("请至少选择一个星期。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var matchedView = _views.FirstOrDefault(v => !string.IsNullOrEmpty(viewUrl) && viewUrl.IndexOf(v.UUID, StringComparison.OrdinalIgnoreCase) >= 0);

            ResultTask.Name = name;
            ResultTask.TaskType = isCustom ? "custom" : (_rbTypeOnesDetail.Checked ? "ones_detail" : "ones");
            ResultTask.WebhookUrl = webhook;
            ResultTask.ViewUrl = viewUrl;
            if (matchedView != null) ResultTask.ViewName = matchedView.Name;
            ResultTask.OnlyUnscheduled = _chkOnlyUnscheduled.Checked;
            ResultTask.CustomContent = customContent;
            ResultTask.CustomLink = customLink;
            ResultTask.MentionAll = _chkMentionAll.Checked;
            ResultTask.IsOnce = _rbOnce.Checked;
            ResultTask.OnceDate = _dtpOnceDate.Value.ToString("yyyy-MM-dd");
            ResultTask.DaysOfWeek = pickedDays;
            ResultTask.TimesText = string.Join(", ", times.Select(t => t.ToString(@"hh\:mm")));
            ResultTask.Enabled = true;

            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // ─── 主窗口（顶部全局 ONES 账号 + 多任务管理列表）────────────────────────
    internal class MainForm : Form
    {
        private TextBox _txtBaseUrl;
        private TextBox _txtEmail;
        private TextBox _txtPassword;
        private Button _btnRefreshViews;

        private ListView _lvTasks;
        private Button _btnAddTask;
        private Button _btnEditTask;
        private Button _btnDeleteTask;

        private Label _lblStatus;
        private Button _btnStart;
        private Button _btnStop;
        private Button _btnRunNow;
        private Button _btnDryRun;
        private TextBox _txtLog;

        private readonly Timer _schedulerTimer = new Timer();
        private bool _schedulerRunning;
        private bool _isPushing;

        private List<PushTask> _tasks = new List<PushTask>();
        private bool _suppressListCheck;
        private List<OnesViewItem> _views = new List<OnesViewItem>();

        public MainForm()
        {
            var cfg = BotConfig.Load();
            _tasks = ScheduleHelper.LoadTasks(cfg);
            InitUI(cfg);
            RenderTaskList();

            _schedulerTimer.Interval = 1000;
            _schedulerTimer.Tick += OnSchedulerTick;

            FormClosing += (s, e) =>
            {
                SaveAccountToConfig();
                StopScheduler(true);
            };

            Shown += async (s, e) =>
            {
                AppendLog("已就绪。每个推送任务可独立配置 Webhook 与 ONES 视图；关闭窗口即停止所有定时任务。");
                if (!string.IsNullOrWhiteSpace(_txtBaseUrl.Text) &&
                    !string.IsNullOrWhiteSpace(_txtEmail.Text) &&
                    !string.IsNullOrWhiteSpace(_txtPassword.Text))
                {
                    await RefreshViewsAsync(true);
                }
            };
        }

        private void InitUI(BotConfig cfg)
        {
            Text = "企业微信群 定时推送助手（ONES 视图 / 自定义消息）";
            try { Icon = Icon.ExtractAssociatedIcon(AppPaths.ExePath); } catch { }
            Size = new Size(780, 704);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9.5f);

            // 顶部：全局 ONES 服务地址与登录账号
            Controls.Add(new Label
            {
                Text = "ONES 服务地址（如 https://ones.example.com，也可直接粘贴任意 ONES 页面链接自动识别）：",
                Location = new Point(20, 12),
                Size = new Size(724, 22)
            });
            _txtBaseUrl = new TextBox { Location = new Point(20, 34), Size = new Size(724, 26), Text = cfg.BaseUrl ?? "" };
            Controls.Add(_txtBaseUrl);

            Controls.Add(new Label { Text = "ONES 登录邮箱：", Location = new Point(20, 68), Size = new Size(250, 22) });
            _txtEmail = new TextBox { Location = new Point(20, 92), Size = new Size(280, 26), Text = cfg.Email ?? "" };
            Controls.Add(_txtEmail);

            Controls.Add(new Label { Text = "ONES 登录密码：", Location = new Point(314, 68), Size = new Size(250, 22) });
            _txtPassword = new TextBox { Location = new Point(314, 92), Size = new Size(280, 26), UseSystemPasswordChar = true, Text = cfg.Password ?? "" };
            Controls.Add(_txtPassword);

            _btnRefreshViews = new Button { Text = "登录并刷新视图", Location = new Point(608, 90), Size = new Size(136, 28) };
            _btnRefreshViews.Click += async (s, e) => await RefreshViewsAsync(false);
            Controls.Add(_btnRefreshViews);

            // 中间：推送任务管理区
            Controls.Add(new Label { Text = "推送任务列表（勾选启用，双击编辑）：", Location = new Point(20, 136), Size = new Size(410, 22) });

            _btnAddTask = new Button
            {
                Text = "+ 新增推送任务",
                Location = new Point(442, 132),
                Size = new Size(122, 28),
                BackColor = Color.FromArgb(40, 167, 69),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _btnAddTask.Click += (s, e) => OnAddTask();
            Controls.Add(_btnAddTask);

            _btnEditTask = new Button { Text = "编辑任务", Location = new Point(572, 132), Size = new Size(82, 28) };
            _btnEditTask.Click += (s, e) => OnEditSelectedTask();
            Controls.Add(_btnEditTask);

            _btnDeleteTask = new Button { Text = "删除任务", Location = new Point(662, 132), Size = new Size(82, 28) };
            _btnDeleteTask.Click += (s, e) => OnDeleteSelectedTask();
            Controls.Add(_btnDeleteTask);

            _lvTasks = new ListView
            {
                Location = new Point(20, 166),
                Size = new Size(724, 180),
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                CheckBoxes = true,
                MultiSelect = false
            };
            _lvTasks.Columns.Add("任务名称", 118);
            _lvTasks.Columns.Add("推送内容", 142);
            _lvTasks.Columns.Add("目标群 Webhook", 114);
            _lvTasks.Columns.Add("频率 / 周期", 108);
            _lvTasks.Columns.Add("时间点", 90);
            _lvTasks.Columns.Add("下次推送", 128);
            _lvTasks.ItemChecked += OnTaskItemChecked;
            _lvTasks.DoubleClick += (s, e) => OnEditSelectedTask();
            Controls.Add(_lvTasks);

            // 状态栏与控制按钮
            _lblStatus = new Label
            {
                Text = "定时状态：未启动（关闭窗口即自动停止所有任务）",
                Location = new Point(20, 356),
                Size = new Size(724, 22),
                ForeColor = Color.FromArgb(90, 90, 90)
            };
            Controls.Add(_lblStatus);

            _btnStart = new Button
            {
                Text = "启动定时推送",
                Location = new Point(20, 386),
                Size = new Size(150, 36),
                BackColor = Color.FromArgb(24, 144, 255),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _btnStart.Click += (s, e) => OnStartClick();
            Controls.Add(_btnStart);

            _btnStop = new Button { Text = "停止定时推送", Location = new Point(182, 386), Size = new Size(124, 36), Enabled = false };
            _btnStop.Click += (s, e) => StopScheduler(false);
            Controls.Add(_btnStop);

            _btnRunNow = new Button { Text = "立即推送选中任务", Location = new Point(448, 386), Size = new Size(146, 36) };
            _btnRunNow.Click += async (s, e) => await OnRunSelectedTaskAsync(false);
            Controls.Add(_btnRunNow);

            _btnDryRun = new Button { Text = "预览选中任务", Location = new Point(606, 386), Size = new Size(138, 36) };
            _btnDryRun.Click += async (s, e) => await OnRunSelectedTaskAsync(true);
            Controls.Add(_btnDryRun);

            Controls.Add(new Label { Text = "运行日志：", Location = new Point(20, 434), Size = new Size(200, 20) });
            _txtLog = new TextBox
            {
                Location = new Point(20, 456),
                Size = new Size(724, 195),
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                ReadOnly = true,
                BackColor = Color.White
            };
            Controls.Add(_txtLog);
        }

        private PushTask GetSelectedTask()
        {
            if (_lvTasks.SelectedItems.Count > 0)
                return _lvTasks.SelectedItems[0].Tag as PushTask;
            return _tasks.FirstOrDefault(t => t.Enabled) ?? _tasks.FirstOrDefault();
        }

        private void RenderTaskList()
        {
            string prevSelectedId = "";
            if (_lvTasks.SelectedItems.Count > 0)
            {
                var prevTask = _lvTasks.SelectedItems[0].Tag as PushTask;
                if (prevTask != null) prevSelectedId = prevTask.Id;
            }

            _suppressListCheck = true;
            _lvTasks.BeginUpdate();
            _lvTasks.Items.Clear();
            var now = DateTime.Now;
            foreach (var t in _tasks)
            {
                // 如果已加载视图列表，自动补全视图名称
                if (string.IsNullOrWhiteSpace(t.ViewName) && !string.IsNullOrWhiteSpace(t.ViewUrl) && _views.Count > 0)
                {
                    var mv = _views.FirstOrDefault(v => t.ViewUrl.IndexOf(v.UUID, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (mv != null) t.ViewName = mv.Name;
                }

                var next = t.GetNextRunTime(now);
                string nextText = !t.Enabled ? "已暂停" : (next.HasValue ? next.Value.ToString("MM-dd HH:mm") : "已过期/无");
                var item = new ListViewItem(t.Name) { Checked = t.Enabled, Tag = t };
                item.SubItems.Add(t.GetContentDisplay());
                item.SubItems.Add(t.GetWebhookDisplay());
                item.SubItems.Add(t.GetCycleSummary());
                item.SubItems.Add(t.TimesText);
                item.SubItems.Add(nextText);
                if (t.Id == prevSelectedId) item.Selected = true;
                _lvTasks.Items.Add(item);
            }
            _lvTasks.EndUpdate();
            _suppressListCheck = false;
            UpdateStatusLabel();
        }

        private void OnTaskItemChecked(object sender, ItemCheckedEventArgs e)
        {
            if (_suppressListCheck) return;
            var task = e.Item.Tag as PushTask;
            if (task == null) return;
            task.Enabled = e.Item.Checked;
            ScheduleHelper.SaveTasks(_tasks);
            var next = task.GetNextRunTime(DateTime.Now);
            e.Item.SubItems[5].Text = !task.Enabled ? "已暂停" : (next.HasValue ? next.Value.ToString("MM-dd HH:mm") : "已过期/无");
            UpdateStatusLabel();
        }

        private void OnAddTask()
        {
            SaveAccountToConfig();
            using (var dlg = new TaskEditorDialog(_views, () => RefreshViewsAsync(false)))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _tasks.Add(dlg.ResultTask);
                    ScheduleHelper.SaveTasks(_tasks);
                    RenderTaskList();
                    AppendLog(string.Format("已新增任务「{0}」：{1}，{2} {3}",
                        dlg.ResultTask.Name, dlg.ResultTask.GetContentDisplay(), dlg.ResultTask.GetCycleSummary(), dlg.ResultTask.TimesText));
                }
            }
        }

        private void OnEditSelectedTask()
        {
            if (_lvTasks.SelectedItems.Count == 0)
            {
                MessageBox.Show("请先在列表中选中一个任务。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var target = _lvTasks.SelectedItems[0].Tag as PushTask;
            if (target == null) return;

            SaveAccountToConfig();
            using (var dlg = new TaskEditorDialog(_views, () => RefreshViewsAsync(false), target))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    int idx = _tasks.FindIndex(x => x.Id == target.Id);
                    if (idx >= 0) _tasks[idx] = dlg.ResultTask;
                    ScheduleHelper.SaveTasks(_tasks);
                    RenderTaskList();
                    AppendLog(string.Format("已更新任务「{0}」：{1}，{2} {3}",
                        dlg.ResultTask.Name, dlg.ResultTask.GetContentDisplay(), dlg.ResultTask.GetCycleSummary(), dlg.ResultTask.TimesText));
                }
            }
        }

        private void OnDeleteSelectedTask()
        {
            if (_lvTasks.SelectedItems.Count == 0)
            {
                MessageBox.Show("请先在列表中选中要删除的任务。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var target = _lvTasks.SelectedItems[0].Tag as PushTask;
            if (target == null) return;

            _tasks.RemoveAll(x => x.Id == target.Id);
            ScheduleHelper.SaveTasks(_tasks);
            RenderTaskList();
            AppendLog(string.Format("已删除推送任务「{0}」。", target.Name));
        }

        private BotConfig SaveAccountToConfig()
        {
            var cfg = BotConfig.Load();
            cfg.ApplyServerInput(_txtBaseUrl.Text);
            if (!string.IsNullOrEmpty(cfg.BaseUrl) && _txtBaseUrl.Text.Trim() != cfg.BaseUrl)
            {
                _txtBaseUrl.Text = cfg.BaseUrl;
            }
            cfg.Email = _txtEmail.Text.Trim();
            cfg.Password = _txtPassword.Text.Trim();
            cfg.Save();
            return cfg;
        }

        private void SetBusy(bool busy)
        {
            bool enabled = !busy;
            _btnStart.Enabled = enabled && !_schedulerRunning;
            _btnStop.Enabled = enabled && _schedulerRunning;
            _btnRunNow.Enabled = enabled;
            _btnDryRun.Enabled = enabled;
            _btnRefreshViews.Enabled = enabled;
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        }

        private void AppendLog(string text)
        {
            _txtLog.AppendText(string.Format("[{0:HH:mm:ss}] {1}\r\n", DateTime.Now, text));
            _txtLog.SelectionStart = _txtLog.TextLength;
            _txtLog.ScrollToCaret();
        }

        private void UpdateStatusLabel()
        {
            if (!_schedulerRunning)
            {
                _lblStatus.ForeColor = Color.FromArgb(90, 90, 90);
                _lblStatus.Text = "定时状态：未启动（关闭窗口即自动停止所有任务）";
                return;
            }

            var now = DateTime.Now;
            DateTime? earliest = null;
            string earliestName = "";
            foreach (var t in _tasks.Where(x => x.Enabled))
            {
                var next = t.GetNextRunTime(now);
                if (next.HasValue && (!earliest.HasValue || next.Value < earliest.Value))
                {
                    earliest = next.Value;
                    earliestName = t.Name;
                }
            }

            _lblStatus.ForeColor = Color.FromArgb(20, 120, 60);
            if (earliest.HasValue)
            {
                var diff = earliest.Value - now;
                string remain = diff.Days > 0
                    ? string.Format("{0}天 {1:D2}:{2:D2}:{3:D2}", diff.Days, diff.Hours, diff.Minutes, diff.Seconds)
                    : string.Format("{0:D2}:{1:D2}:{2:D2}", diff.Hours, diff.Minutes, diff.Seconds);
                _lblStatus.Text = string.Format("定时状态：运行中｜下个任务「{0}」{1:yyyy-MM-dd HH:mm}（倒计时 {2}）｜关窗即停", earliestName, earliest.Value, remain);
            }
            else
            {
                _lblStatus.Text = "定时状态：运行中（当前无待触发的已启用任务）｜关窗即停";
            }
        }

        private async void OnSchedulerTick(object sender, EventArgs e)
        {
            if (!_schedulerRunning) return;
            UpdateStatusLabel();

            if (_isPushing) return;
            var now = DateTime.Now;
            string slot = now.ToString("yyyy-MM-dd HH:mm");
            var curMin = new TimeSpan(now.Hour, now.Minute, 0);
            int curDow = (int)now.DayOfWeek;
            string todayStr = now.ToString("yyyy-MM-dd");

            foreach (var task in _tasks.Where(t => t.Enabled).ToList())
            {
                if (task.LastFiredSlot == slot) continue;
                var times = task.GetParsedTimes();
                if (!times.Contains(curMin)) continue;

                bool dayMatch = task.IsOnce
                    ? string.Equals(task.OnceDate, todayStr, StringComparison.Ordinal)
                    : (task.DaysOfWeek != null && task.DaysOfWeek.Contains(curDow));
                if (!dayMatch) continue;

                task.LastFiredSlot = slot;
                if (task.IsOnce && !task.GetNextRunTime(now.AddMinutes(1)).HasValue)
                {
                    task.Enabled = false;
                }
                ScheduleHelper.SaveTasks(_tasks);
                RenderTaskList();

                AppendLog(string.Format("触发定时任务「{0}」({1})...", task.Name, slot));
                await ExecuteTaskAsync(task, false, "定时任务：" + task.Name);
                break;
            }
        }

        private void OnStartClick()
        {
            var enabledTasks = _tasks.Where(t => t.Enabled).ToList();
            if (enabledTasks.Count == 0)
            {
                MessageBox.Show("请至少启用或新增一个推送任务。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool hasOnesTask = enabledTasks.Any(t => !t.IsCustomMessage());
            if (hasOnesTask && (string.IsNullOrWhiteSpace(_txtEmail.Text) || string.IsNullOrWhiteSpace(_txtPassword.Text)))
            {
                MessageBox.Show("已启用的任务中包含 ONES 视图任务，请先填写 ONES 登录邮箱和密码。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var badTask = enabledTasks.FirstOrDefault(t =>
                string.IsNullOrWhiteSpace(t.WebhookUrl) ||
                (t.IsCustomMessage() ? string.IsNullOrWhiteSpace(t.CustomContent) : string.IsNullOrWhiteSpace(t.ViewUrl)));
            if (badTask != null)
            {
                MessageBox.Show(string.Format("任务「{0}」配置不完整（缺少 Webhook、视图链接或消息正文），请双击完善后再启动。", badTask.Name),
                    "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SaveAccountToConfig();
            ScheduleHelper.SaveTasks(_tasks);
            _schedulerRunning = true;
            _schedulerTimer.Start();
            _btnStart.Enabled = false;
            _btnStop.Enabled = true;
            RenderTaskList();
            AppendLog(string.Format("[已启动] 定时推送已开启，共监控 {0} 个已启用任务（关闭窗口即自动停止）。", enabledTasks.Count));
        }

        private void StopScheduler(bool silent)
        {
            bool wasRunning = _schedulerRunning;
            _schedulerRunning = false;
            _schedulerTimer.Stop();
            _btnStart.Enabled = true;
            _btnStop.Enabled = false;
            UpdateStatusLabel();
            if (!silent && wasRunning)
            {
                AppendLog("[已停止] 所有定时推送任务已停止。");
            }
        }

        private async Task<List<OnesViewItem>> RefreshViewsAsync(bool silent)
        {
            if (string.IsNullOrWhiteSpace(_txtBaseUrl.Text))
            {
                if (!silent) MessageBox.Show("请先填写 ONES 服务地址（例如 https://ones.example.com）。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return _views;
            }
            if (string.IsNullOrWhiteSpace(_txtEmail.Text) || string.IsNullOrWhiteSpace(_txtPassword.Text))
            {
                if (!silent) MessageBox.Show("请先填写 ONES 登录邮箱和密码。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return _views;
            }
            SetBusy(true);
            try
            {
                var cfg = SaveAccountToConfig();
                AppendLog("正在登录 ONES 并拉取筛选器视图列表...");
                var client = new OnesClient(cfg);
                _views = await client.ListViewsAsync();
                cfg.Save(); // 持久化登录时自动识别到的 TeamUUID
                RenderTaskList();
                AppendLog(string.Format("已加载 {0} 个 ONES 筛选器视图，新增/编辑任务时可直接下拉选择。", _views.Count));
                return _views;
            }
            catch (Exception ex)
            {
                AppendLog("[失败] 拉取视图列表失败：" + ex.Message);
                return _views;
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async Task OnRunSelectedTaskAsync(bool dryRun)
        {
            var task = GetSelectedTask();
            if (task == null)
            {
                MessageBox.Show("请先新增一个推送任务。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            await ExecuteTaskAsync(task, dryRun, dryRun ? "预览：" + task.Name : "立即推送：" + task.Name);
        }

        private async Task ExecuteTaskAsync(PushTask task, bool dryRun, string reason)
        {
            if (_isPushing) return;
            if (!dryRun && string.IsNullOrWhiteSpace(task.WebhookUrl))
            {
                MessageBox.Show(string.Format("任务「{0}」未配置企业微信 Webhook 地址。", task.Name), "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // ── 分支 1：自定义消息任务（无需 ONES 账号）─────────────────────
            if (task.IsCustomMessage())
            {
                if (string.IsNullOrWhiteSpace(task.CustomContent))
                {
                    MessageBox.Show(string.Format("任务「{0}」未填写消息正文。", task.Name), "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _isPushing = true;
                SetBusy(true);
                try
                {
                    string preview = WecomSender.BuildCustomPayloadPreview(task);
                    if (dryRun)
                    {
                        AppendLog(string.Format("({0}) 消息预览（{1}）：\r\n{2}",
                            reason, task.MentionAll ? "文本 + @所有人" : "Markdown", preview.Replace("\n", "\r\n")));
                    }
                    else
                    {
                        await WecomSender.SendCustomTaskAsync(task);
                        Logger.Info(string.Format("({0}) 自定义消息推送成功。", reason));
                        AppendLog(string.Format("[成功] 自定义消息任务「{0}」已推送到目标企业微信群！", task.Name));
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex.Message);
                    AppendLog("[失败] " + ex.Message);
                }
                finally
                {
                    _isPushing = false;
                    SetBusy(false);
                }
                return;
            }

            // ── 分支 2：ONES 视图汇总任务 ────────────────────────────────────
            if (string.IsNullOrWhiteSpace(_txtEmail.Text) || string.IsNullOrWhiteSpace(_txtPassword.Text))
            {
                MessageBox.Show("请先填写 ONES 登录邮箱和密码。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(task.ViewUrl))
            {
                MessageBox.Show(string.Format("任务「{0}」未配置 ONES 视图链接。", task.Name), "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _isPushing = true;
            SetBusy(true);
            try
            {
                var baseCfg = SaveAccountToConfig();
                var runCfg = baseCfg.CloneForTask(task);
                AppendLog(string.Format("({0}) 正在拉取视图 {1}...", reason, task.GetViewDisplay()));
                var client = new OnesClient(runCfg);
                var result = await client.FetchViewTasksAsync();

                if (task.ViewName != result.ViewName)
                {
                    task.ViewName = result.ViewName;
                    ScheduleHelper.SaveTasks(_tasks);
                    RenderTaskList();
                }

                var messages = task.IsOnesDetail()
                    ? Formatter.FormatGroupedScheduleMessages(runCfg, result.ViewName, result.Tasks, task.OnlyUnscheduled)
                    : Formatter.FormatSummaryMessages(runCfg, result.ViewName, result.Tasks);
                AppendLog(string.Format("拉取完成：视图「{0}」，共 {1} 条工作项，将分为 {2} 条消息。", result.ViewName, result.Tasks.Count, messages.Count));

                if (dryRun)
                {
                    foreach (var m in messages) AppendLog("\r\n" + m.Replace("\n", "\r\n"));
                }
                else
                {
                    await WecomSender.SendMessagesAsync(runCfg.WecomWebhookUrl, messages);
                    Logger.Info(string.Format("({0}) 推送成功：视图=\"{1}\"，共 {2} 条工作项。", reason, result.ViewName, result.Tasks.Count));
                    AppendLog(string.Format("[成功] 任务「{0}」已推送到目标企业微信群！", task.Name));
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex.Message);
                AppendLog("[失败] " + ex.Message);
            }
            finally
            {
                _isPushing = false;
                SetBusy(false);
            }
        }
    }
}
