using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace RemnawaveMonitor;

// Общий код программы на ПК и бота на сервере: API панели и разбор ответа.

// Откуда брать данные: адрес и токен панели, окно «онлайн»
public interface IPanelConfig
{
    string BaseUrl { get; }
    string ApiToken { get; }
    int OnlineWindowSec { get; }
}

public record UserRow(
    string Username, string Status, string Traffic, string LastNode, string Online, bool IsOnline, string LastNodeCountry,
    double TrafficBytes, DateTimeOffset? LastSeen, bool HasLimit, double TrafficPct, string TrafficLevel,
    string ExpireNote, string ExpireLevel, string SubscriptionUrl,
    string UserId = "", string UserUuid = "", string Ip = "", string IpTip = "",
    string Raw = "",    // исходный JSON пользователя из панели — для карточки пользователя
    int Devices = -1, int DeviceLimit = 0)   // зарегистрированные устройства (HWID): -1 — нет данных; лимит 0 — без лимита
{
    // «2/3» или «2»; пусто, пока данных нет
    public string DevicesText => Devices < 0 ? "—" : DeviceLimit > 0 ? $"{Devices}/{DeviceLimit}" : Devices.ToString();
    public string DevicesLevel => Devices < 0 ? "none" : DeviceLimit > 0 && Devices >= DeviceLimit ? "warn" : Devices == 0 ? "zero" : "ok";
    public string DevicesTip => Devices < 0 ? "нет данных об устройствах (HWID)"
        : $"зарегистрировано устройств: {Devices}" + (DeviceLimit > 0 ? $" из {DeviceLimit}" + (Devices >= DeviceLimit ? " — лимит исчерпан" : "") : " (лимита нет)");
}

// Устройство пользователя (HWID) и трафик по дням / по нодам — для карточки пользователя
public record UserDevice(string Platform, string Os, string Model, string Agent, string Ip, DateTimeOffset? Created, DateTimeOffset? Updated);
public record DayUsage(DateTime Day, double Bytes);
public record NodeUsage(string Name, string Country, double Bytes);

public record NodeRow(
    string Name, string Country, string Status, string Xray, string Cpu,
    string MemText, string MemPctText, double MemPct, string MemLevel,
    string Load, string Down, string Up,
    string TrafficText, bool HasLimit, double TrafficPct, string TrafficLevel,
    int UsersOnline, bool Connected, bool XrayOk, string Address,
    string BillingText = "", string BillingLevel = "",
    string NodeVersion = "", string XrayVersion = "", string VersionText = "", string VersionLevel = "",
    string MutedText = "", string NodeUuid = "", string BillingShort = "")
{
    // Память — из данных панели
    public double RamVal => MemPct;
    public string RamPctText => MemPctText != "" ? MemPctText : "—";
    public string RamLevel => MemPctText != "" ? MemLevel : "none";
    public string RamTip => MemText != "—" ? MemText : "нет данных";
    // «2 vCPU · load 0.10 0.20 0.15»
    public string LoadText => string.Join(" · ", new[] { Cpu != "—" ? Cpu : "", Load }.Where(x => x != ""));
}
public record Snapshot(List<UserRow> Users, List<NodeRow> Nodes, DateTime At);

// Трафик нод по дням — вкладка «Статистика»
public record NodeSeries(string Uuid, string Name, string Country, double[] Daily)
{
    public double Total => Daily.Sum();
}
public record NodeStats(List<DateTime> Days, List<NodeSeries> Series)
{
    public double[] DayTotals => Enumerable.Range(0, Days.Count).Select(i => Series.Sum(x => x.Daily[i])).ToArray();
    public double Total => Series.Sum(x => x.Total);
}

public class Api
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    // Расхождение часов этого компьютера с панелью (по заголовку Date её ответов). «Онлайн» и сроки считаются
    // по времени панели: если часы ПК спешат на минуту, клиенты иначе выглядели бы офлайн раньше времени.
    public static TimeSpan ClockOffset { get; private set; }
    public static DateTimeOffset Now => DateTimeOffset.UtcNow + ClockOffset;

    static void TrackClock(HttpResponseMessage res)
    {
        if (res.Headers.Date is not DateTimeOffset d) return;
        var off = d - DateTimeOffset.UtcNow;
        ClockOffset = Math.Abs(off.TotalSeconds) >= 5 ? off : TimeSpan.Zero;   // Date — с точностью до секунды
    }

    // IP активных подключений пользователей на ноде (панель 3.x: /api/connections, 2.x: /api/ip-control).
    // Панель опрашивает ноду асинхронно: сначала задание, потом результат. -> (id пользователя, IP, когда виден)
    public async Task<List<(string user, string ip, DateTimeOffset seen)>> FetchNodeIpsAsync(IPanelConfig s, string nodeUuid)
    {
        string jobJson;
        string resultPath;
        try
        {
            jobJson = await SendAsync(s, HttpMethod.Post, $"/api/connections/by-node/{nodeUuid}");
            resultPath = "/api/connections/by-node/";
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            jobJson = await SendAsync(s, HttpMethod.Post, $"/api/ip-control/fetch-users-ips/{nodeUuid}");
            resultPath = "/api/ip-control/fetch-users-ips/result/";
        }
        string jobId;
        using (var jd = JsonDocument.Parse(jobJson)) jobId = J.S(jd.RootElement, "response", "jobId");
        if (jobId == "") throw new Exception("панель не вернула jobId");

        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(1500);
            using var d = JsonDocument.Parse(await SendAsync(s, HttpMethod.Get, resultPath + jobId));
            var r = J.P(d.RootElement, "response");
            if (r is not JsonElement resp) break;
            if (J.P(resp, "isFailed") is { ValueKind: JsonValueKind.True }) throw new Exception("нода не ответила на запрос подключений");
            if (J.P(resp, "isCompleted") is not { ValueKind: JsonValueKind.True }) continue;
            var list = new List<(string, string, DateTimeOffset)>();
            if (J.P(resp, "result", "users") is { ValueKind: JsonValueKind.Array } users)
                foreach (var u in users.EnumerateArray())
                {
                    var id = J.S(u, "userId");
                    if (u.TryGetProperty("ips", out var ips) && ips.ValueKind == JsonValueKind.Array)
                        foreach (var ip in ips.EnumerateArray())
                        {
                            DateTimeOffset.TryParse(J.S(ip, "lastSeen"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var seen);
                            list.Add((id, J.S(ip, "ip"), seen));
                        }
                }
            return list;
        }
        throw new Exception("панель не дождалась ответа ноды");
    }

    // Запрос к панели. Внутри сети Docker (http://remnawave:3000) панель требует заголовки обратного прокси —
    // без них отвечает отказом, поэтому для адресов http:// они добавляются.
    static HttpRequestMessage Request(IPanelConfig s, HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, s.BaseUrl.TrimEnd('/') + path);
        if (!string.IsNullOrEmpty(s.ApiToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.ApiToken);
        if (s.BaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1");
            req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        }
        return req;
    }

    async Task<string> SendAsync(IPanelConfig s, HttpMethod method, string path)
    {
        using var req = Request(s, method, path);
        if (method == HttpMethod.Post) req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var res = await _http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync();
    }

    // Запрос с телом JSON; при ошибке — текст ответа панели в исключении (чтобы было видно причину)
    async Task<(int code, string body)> SendJsonAsync(IPanelConfig s, HttpMethod method, string path, object body)
    {
        using var req = Request(s, method, path);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var res = await _http.SendAsync(req);
        return ((int)res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    static string PanelError(int code, string body)
    {
        try
        {
            using var d = JsonDocument.Parse(body);
            var m = J.S(d.RootElement, "message");
            if (m != "") return $"{code}: {m}";
        }
        catch { }
        return code == 401 || code == 403 ? $"{code}: у API-токена нет права изменять пользователей" : $"ошибка {code}";
    }

    // Продление подписки на months месяцев. Панель 3.x: POST /api/users/{id}/actions/extend (если подписка истекла —
    // от сегодняшнего дня, иначе от текущей даты окончания); 2.x: PATCH /api/users с новой датой. -> новая дата окончания
    public async Task<DateTimeOffset> ExtendUserAsync(IPanelConfig s, UserRow u, int months)
    {
        DateTimeOffset.TryParse(u.Raw != "" ? J.S(JsonDocument.Parse(u.Raw).RootElement, "expireAt") : "", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var exp);
        var now = Now;
        var from = exp > now ? exp : now;
        var target = from.AddMonths(months);
        int days = Math.Max(1, (int)Math.Round((target - from).TotalDays));

        if (u.UserId != "")
        {
            var (code, body) = await SendJsonAsync(s, HttpMethod.Post, $"/api/users/{u.UserId}/actions/extend", new { days });
            if (code is >= 200 and < 300)
            {
                using var d = JsonDocument.Parse(body);
                return DateTimeOffset.TryParse(J.S(d.RootElement, "response", "expireAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e) ? e : target;
            }
            if (code != 404 && code != 405) throw new Exception(PanelError(code, body));
        }
        // старая панель: новая дата целиком
        var (c2, b2) = await SendJsonAsync(s, HttpMethod.Patch, "/api/users",
            new Dictionary<string, object> { ["uuid"] = u.UserUuid, ["expireAt"] = target.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), ["status"] = "ACTIVE" });
        if (c2 is >= 200 and < 300) return target;
        throw new Exception(PanelError(c2, b2));
    }

    async Task<string> GetAsync(IPanelConfig s, string path, int attempts = 3)
    {
        Exception? last = null;
        for (int i = 0; i < attempts; i++)
        {
            try
            {
                using var req = Request(s, HttpMethod.Get, path);
                using var res = await _http.SendAsync(req);
                res.EnsureSuccessStatusCode();
                TrackClock(res);
                return await res.Content.ReadAsStringAsync();
            }
            catch (Exception e) { last = e; await Task.Delay(500 * (1 << i)); }
        }
        throw last!;
    }

    // Публичный необязательный запрос (одна попытка): пустая строка при ошибке
    public Task<string> TryGetAsync(IPanelConfig s, string path) => GetOptionalAsync(s, path);

    // Необязательный запрос: при ошибке (старая версия панели и т.п.) просто пустая строка
    async Task<string> GetOptionalAsync(IPanelConfig s, string path)
    {
        try { return await GetAsync(s, path, 1); }
        catch { return ""; }
    }

    public async Task<(string users, string nodes, string metrics, string billing)> FetchAsync(IPanelConfig s)
    {
        var u = FetchUsersAsync(s);
        var n = GetAsync(s, "/api/nodes");
        var m = GetOptionalAsync(s, "/api/system/nodes/metrics");
        var b = GetOptionalAsync(s, "/api/infra-billing/nodes");
        await Task.WhenAll(u, n, m, b);
        return (u.Result, n.Result, m.Result, b.Result);
    }

    // Сырой текст Prometheus-метрик (Basic Auth) — пока только для сохранения в файл и разбора формата
    // Устройства (HWID) пользователя. Панель 3.x: /api/hwid/devices/{id}, 2.x: /api/hwid/devices/{uuid}.
    // null — у панели нет такого API или у токена нет прав.
    public async Task<List<UserDevice>?> GetUserDevicesAsync(IPanelConfig s, string id, string uuid)
    {
        string json = "";
        if (id != "") json = await GetOptionalAsync(s, $"/api/hwid/devices/{id}");
        if (json == "" && uuid != "") json = await GetOptionalAsync(s, $"/api/hwid/devices/{uuid}");
        if (json == "") return null;
        using var d = JsonDocument.Parse(json);
        var list = new List<UserDevice>();
        foreach (var x in J.Items(d.RootElement, "devices"))
            list.Add(new UserDevice(J.S(x, "platform"), J.S(x, "osVersion"), J.S(x, "deviceModel"), J.S(x, "userAgent"),
                J.S(x, "requestIp"), Date(J.S(x, "createdAt")), Date(J.S(x, "updatedAt"))));
        return list.OrderByDescending(x => x.Updated ?? x.Created).ToList();
    }

    // Число устройств (HWID) у каждого пользователя: весь список устройств панели постранично.
    // Ключ — id пользователя (панель 3.x) или uuid (2.x). null — у панели нет такого API или у токена нет прав.
    public async Task<Dictionary<string, int>?> GetDeviceCountsAsync(IPanelConfig s)
    {
        var map = new Dictionary<string, int>();
        const int size = 500;
        for (int start = 0, guard = 0; guard < 100; start += size, guard++)
        {
            var json = await GetOptionalAsync(s, $"/api/hwid/devices?start={start}&size={size}");
            if (json == "") return start == 0 ? null : map;
            using var d = JsonDocument.Parse(json);
            int n = 0;
            foreach (var x in J.Items(d.RootElement, "devices"))
            {
                var key = J.S(x, "userId");
                if (key == "") key = J.S(x, "userUuid");
                if (key != "") map[key] = map.GetValueOrDefault(key) + 1;
                n++;
            }
            int total = (int)J.N(d.RootElement, "response", "total");
            if (n < size || start + n >= total) break;
        }
        return map;
    }

    static DateTimeOffset? Date(string s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    // Трафик пользователя по дням и по нодам за последние days дней.
    // Панель 3.x: /api/bandwidth-stats/users/{id}?start&end (даты), 2.x: /api/users/stats/usage/{uuid}/range?start&end.
    public async Task<(List<DayUsage> days, List<NodeUsage> nodes)?> GetUserUsageAsync(IPanelConfig s, string id, string uuid, int days)
    {
        var end = Now.UtcDateTime.Date;
        var start = end.AddDays(-(days - 1));
        var dayMap = Enumerable.Range(0, days).ToDictionary(i => start.AddDays(i), _ => 0.0);
        var nodeMap = new Dictionary<string, (string country, double bytes)>();

        if (id != "")
        {
            var json = await GetOptionalAsync(s, $"/api/bandwidth-stats/users/{id}?start={start:yyyy-MM-dd}&end={end:yyyy-MM-dd}&topNodesLimit=50");
            if (json != "")
            {
                using var d = JsonDocument.Parse(json);
                if (J.P(d.RootElement, "response") is JsonElement r && r.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array)
                {
                    var dates = cats.EnumerateArray().Select(c => DateTime.TryParse(c.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t.Date : (DateTime?)null).ToList();
                    if (r.TryGetProperty("series", out var series) && series.ValueKind == JsonValueKind.Array)
                        foreach (var sr in series.EnumerateArray())
                        {
                            var name = J.S(sr, "name");
                            double total = J.N(sr, "total");
                            if (sr.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                            {
                                int i = 0;
                                double sum = 0;
                                foreach (var v in data.EnumerateArray())
                                {
                                    if (i < dates.Count && dates[i] is DateTime day && v.ValueKind == JsonValueKind.Number)
                                    {
                                        dayMap[day] = dayMap.GetValueOrDefault(day) + v.GetDouble();
                                        sum += v.GetDouble();
                                    }
                                    i++;
                                }
                                if (total == 0) total = sum;
                            }
                            if (name != "") nodeMap[name] = (J.S(sr, "countryCode"), nodeMap.GetValueOrDefault(name).bytes + total);
                        }
                    return Result(dayMap, nodeMap);
                }
            }
        }
        if (uuid != "")
        {
            var json = await GetOptionalAsync(s, $"/api/users/stats/usage/{uuid}/range?start={start:yyyy-MM-ddTHH:mm:ss.fffZ}&end={end.AddDays(1).AddMilliseconds(-1):yyyy-MM-ddTHH:mm:ss.fffZ}");
            if (json != "")
            {
                using var d = JsonDocument.Parse(json);
                var root = d.RootElement.TryGetProperty("response", out var rr) ? rr : d.RootElement;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    foreach (var x in root.EnumerateArray())
                    {
                        double total = J.N(x, "total");
                        if (Date(J.S(x, "date")) is DateTimeOffset dt) dayMap[dt.UtcDateTime.Date] = dayMap.GetValueOrDefault(dt.UtcDateTime.Date) + total;
                        var name = J.S(x, "nodeName");
                        if (name != "") nodeMap[name] = (J.S(x, "countryCode"), nodeMap.GetValueOrDefault(name).bytes + total);
                    }
                    return Result(dayMap, nodeMap);
                }
            }
        }
        return null;

        static (List<DayUsage>, List<NodeUsage>) Result(Dictionary<DateTime, double> dm, Dictionary<string, (string country, double bytes)> nm) =>
            (dm.OrderBy(k => k.Key).Select(k => new DayUsage(k.Key, k.Value)).ToList(),
             nm.Where(k => k.Value.bytes > 0).OrderByDescending(k => k.Value.bytes).Select(k => new NodeUsage(k.Key, k.Value.country, k.Value.bytes)).ToList());
    }

    // Трафик по нодам и дням за последние days дней (вкладка «Статистика»).
    // Панель 3.x: /api/bandwidth-stats/nodes?start&end&topNodesLimit -> categories (даты) + series (по ноде, data по дням).
    // null — у панели нет такого API или у токена нет прав.
    public async Task<NodeStats?> GetNodesStatsAsync(IPanelConfig s, int days)
    {
        var end = Now.UtcDateTime.Date;
        var start = end.AddDays(-(days - 1));
        var json = await GetOptionalAsync(s, $"/api/bandwidth-stats/nodes?start={start:yyyy-MM-dd}&end={end:yyyy-MM-dd}&topNodesLimit=50");
        if (json == "") return null;
        using var d = JsonDocument.Parse(json);
        if (J.P(d.RootElement, "response") is not JsonElement r || !r.TryGetProperty("series", out var series) || series.ValueKind != JsonValueKind.Array)
            return null;

        var cats = new List<DateTime?>();
        if (r.TryGetProperty("categories", out var c) && c.ValueKind == JsonValueKind.Array)
            foreach (var x in c.EnumerateArray())
                cats.Add(DateTime.TryParse(x.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t.Date : (DateTime?)null);

        var list = new List<NodeSeries>();
        foreach (var sr in series.EnumerateArray())
        {
            var daily = new double[days];
            if (sr.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                int i = 0;
                foreach (var v in data.EnumerateArray())
                {
                    if (i < cats.Count && cats[i] is DateTime day && v.ValueKind == JsonValueKind.Number)
                    {
                        int k = (day - start).Days;
                        if (k >= 0 && k < days) daily[k] += v.GetDouble();
                    }
                    i++;
                }
            }
            list.Add(new NodeSeries(J.S(sr, "uuid"), J.S(sr, "name"), J.S(sr, "countryCode"), daily));
        }
        var days_ = Enumerable.Range(0, days).Select(i => start.AddDays(i)).ToList();
        return new NodeStats(days_, list.Where(x => x.Total > 0).OrderByDescending(x => x.Total).ToList());
    }

    // Порты активных inbound'ов каждой ноды (из профиля конфигурации): их проверяют снаружи. Ключ — uuid ноды.
    public async Task<Dictionary<string, List<int>>> GetNodePortsAsync(IPanelConfig s)
    {
        var res = new Dictionary<string, List<int>>();
        var raw = await GetOptionalAsync(s, "/api/nodes");
        if (raw == "") return res;
        using var doc = JsonDocument.Parse(raw);
        foreach (var n in J.Items(doc.RootElement, "nodes"))
        {
            var ports = new List<int>();
            if (J.P(n, "configProfile", "activeInbounds") is JsonElement ib && ib.ValueKind == JsonValueKind.Array)
                foreach (var i in ib.EnumerateArray())
                    if (J.N(i, "port") is var pt and > 0 and < 65536 && !ports.Contains((int)pt)) ports.Add((int)pt);
            res[J.S(n, "uuid")] = ports;
        }
        return res;
    }

    // Все пользователи: панель отдаёт не больше 1000 за запрос
    async Task<string> FetchUsersAsync(IPanelConfig s)
    {
        var pages = new List<string> { await GetAsync(s, "/api/users?size=1000&start=0") };
        var (count, total) = UsersInPage(pages[0]);
        while (count < total)
        {
            var page = await GetAsync(s, $"/api/users?size=1000&start={count}");
            var got = UsersInPage(page).count;
            if (got == 0) break;
            pages.Add(page);
            count += got;
        }
        return MergeUserPages(pages);
    }

    static (int count, int total) UsersInPage(string json)
    {
        var r = JsonNode.Parse(json)?["response"];
        var count = (r?["users"] as JsonArray)?.Count ?? 0;
        return (count, r?["total"] is JsonValue v && v.TryGetValue<int>(out var t) ? t : count);
    }

    // Склеивает страницы /api/users в ответ того же вида
    public static string MergeUserPages(IReadOnlyList<string> pages)
    {
        if (pages.Count == 1) return pages[0];
        var root = JsonNode.Parse(pages[0])!;
        var users = root["response"]!["users"]!.AsArray();
        foreach (var page in pages.Skip(1))
            foreach (var x in JsonNode.Parse(page)!["response"]!["users"]!.AsArray()) users.Add(x?.DeepClone());
        return root.ToJsonString();
    }

    public static async Task<string> FetchMetricsAsync(string url, string user, string pass)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (user != "")
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}")));
        using var res = await http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync();
    }
}

public static class Fmt
{
    // Флаг страны эмодзи по коду (для Telegram)
    public static string Flag(string cc) =>
        cc.Length == 2 && cc.All(char.IsLetter)
            ? string.Concat(cc.ToUpperInvariant().Select(c => char.ConvertFromUtf32(0x1F1E6 + (c - 'A')))) + " "
            : "";
}

static class J
{
    public static JsonElement? P(JsonElement e, params string[] path)
    {
        foreach (var k in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(k, out e)) return null;
        return e;
    }
    public static string S(JsonElement e, params string[] p)
    {
        if (P(e, p) is not JsonElement x || x.ValueKind == JsonValueKind.Null) return "";
        return x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString();
    }
    public static double N(JsonElement e, params string[] p)
    {
        if (P(e, p) is not JsonElement x) return 0;
        if (x.ValueKind == JsonValueKind.Number) return x.GetDouble();
        if (x.ValueKind == JsonValueKind.String &&
            double.TryParse(x.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
    public static IEnumerable<JsonElement> Items(JsonElement root, string key)
    {
        var r = root.TryGetProperty("response", out var x) ? x : root;
        if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty(key, out var y)) r = y;
        return r.ValueKind == JsonValueKind.Array ? r.EnumerateArray() : Enumerable.Empty<JsonElement>();
    }
    // Рекурсивный поиск поля по имени: пути к system.stats у разных версий панели отличаются
    public static JsonElement? Find(JsonElement e, string name, int depth = 0)
    {
        if (depth > 6 || e.ValueKind != JsonValueKind.Object) return null;
        if (e.TryGetProperty(name, out var v)) return v;
        foreach (var p in e.EnumerateObject())
        {
            var r = Find(p.Value, name, depth + 1);
            if (r != null) return r;
        }
        return null;
    }
    public static string FindS(JsonElement e, string name)
    {
        if (Find(e, name) is not JsonElement x || x.ValueKind != JsonValueKind.String) return "";
        return x.GetString() ?? "";
    }
    public static double Num(JsonElement? e)
    {
        if (e is not JsonElement x) return 0;
        if (x.ValueKind == JsonValueKind.Number) return x.GetDouble();
        if (x.ValueKind == JsonValueKind.String &&
            double.TryParse(x.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
    public static string Compact(double b)
    {
        string[] u = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        int i = 0;
        while (b >= 1024 && i < 4) { b /= 1024; i++; }
        return (b >= 100 ? $"{b:0}" : b >= 10 ? $"{b:0.#}" : $"{b:0.##}") + " " + u[i];
    }
    // "287.02 MiB" / "9.76 GiB" / "0" -> байты
    public static double ParseSize(string s)
    {
        var m = Regex.Match(s.Trim(), @"^([\d.]+)\s*([KMGT]?i?B)?$");
        if (!m.Success) return 0;
        double v = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch
        {
            "KiB" => v * 1024, "MiB" => v * 1024 * 1024, "GiB" => v * Math.Pow(1024, 3), "TiB" => v * Math.Pow(1024, 4), _ => v,
        };
    }
    public static string Bytes(double b)
    {
        string[] u = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        int i = 0;
        while (b >= 1024 && i < 4) { b /= 1024; i++; }
        return $"{b:0.##} {u[i]}";
    }
}

public static class SnapshotBuilder
{
    public static Snapshot Build(string usersJson, string nodesJson, IPanelConfig s, string metricsJson = "", string billingJson = "")
    {
        using var ud = JsonDocument.Parse(usersJson);
        using var nd = JsonDocument.Parse(nodesJson);

        // трафик по нодам: сумма исходящих (outbounds) за период, который ведёт сама панель
        var nodeTraffic = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(metricsJson))
        {
            try
            {
                using var md = JsonDocument.Parse(metricsJson);
                foreach (var m in J.Items(md.RootElement, "nodes"))
                {
                    double down = 0, up = 0;
                    if (m.TryGetProperty("outboundsStats", out var os) && os.ValueKind == JsonValueKind.Array)
                        foreach (var o in os.EnumerateArray())
                        {
                            down += J.ParseSize(J.S(o, "download"));
                            up += J.ParseSize(J.S(o, "upload"));
                        }
                    nodeTraffic[J.S(m, "nodeUuid")] = $"↓{J.Compact(down)} ↑{J.Compact(up)}";
                }
            }
            catch { }
        }

        // даты оплаты нод из биллинга панели (если он там настроен)
        var billing = new Dictionary<string, (DateTimeOffset date, string provider)>();
        if (!string.IsNullOrEmpty(billingJson))
        {
            try
            {
                using var bd = JsonDocument.Parse(billingJson);
                foreach (var bn in J.Items(bd.RootElement, "billingNodes"))
                {
                    var id = J.S(bn, "nodeUuid");
                    if (id == "") id = J.S(bn, "node", "uuid");
                    if (id != "" && DateTimeOffset.TryParse(J.S(bn, "nextBillingAt"), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal, out var due))
                        billing[id] = (due, J.S(bn, "provider", "name"));
                }
            }
            catch { }
        }

        var names = new Dictionary<string, string>();
        var countries = new Dictionary<string, string>();
        var nodes = new List<NodeRow>();
        foreach (var n in J.Items(nd.RootElement, "nodes"))
        {
            var name = J.S(n, "name");
            names[J.S(n, "uuid")] = name;
            countries[J.S(n, "uuid")] = J.S(n, "countryCode");

            bool connected = J.P(n, "isConnected") is { ValueKind: JsonValueKind.True };
            double up = J.N(n, "xrayUptime");
            bool xrayOk = up > 0;
            double cpus = J.N(n, "system", "info", "cpus");
            if (cpus == 0) cpus = J.N(n, "cpuCount");
            double used = J.N(n, "system", "stats", "memoryUsed");
            double total = J.N(n, "system", "info", "memoryTotal");
            if (total == 0) total = J.N(n, "totalRam");
            var t = TimeSpan.FromSeconds(up);

            double rx = 0, tx = 0; string load = "";
            if (J.P(n, "system") is JsonElement sys)
            {
                rx = J.Num(J.Find(sys, "rxBytesPerSec"));
                tx = J.Num(J.Find(sys, "txBytesPerSec"));
                if (J.Find(sys, "loadAvg") is { ValueKind: JsonValueKind.Array } la)
                    load = "load " + string.Join(" ", la.EnumerateArray().Take(3).Select(x =>
                        x.ValueKind == JsonValueKind.Number ? x.GetDouble().ToString("0.00", CultureInfo.InvariantCulture) : "?"));
            }

            double memPct = total > 0 ? Math.Min(1, used / total) : 0;
            string memLevel = memPct >= 0.9 ? "crit" : memPct >= 0.75 ? "warn" : "ok";

            var uuid = J.S(n, "uuid");
            bool hasUsed = n.TryGetProperty("trafficUsedBytes", out var tu) && tu.ValueKind != JsonValueKind.Null;
            double tUsed = J.N(n, "trafficUsedBytes"), tLimit = J.N(n, "trafficLimitBytes");
            bool hasLimit = tLimit > 0;
            double tPct = hasLimit ? Math.Min(1, tUsed / tLimit) : 0;
            string tLevel = tPct >= 0.95 ? "crit" : tPct >= 0.8 ? "warn" : "ok";
            string trafficText = hasUsed
                ? $"{J.Bytes(tUsed)} / {(hasLimit ? J.Bytes(tLimit) : "∞")}"
                : nodeTraffic.GetValueOrDefault(uuid, "—");

            string billText = "", billLevel = "", billShort = "";
            if (billing.TryGetValue(uuid, out var bill))
            {
                var left = bill.date - Api.Now;
                int days = (int)Math.Ceiling(left.TotalDays);
                billText = (left < TimeSpan.Zero ? "оплата просрочена" : days <= 0 ? "оплата сегодня" : $"оплата через {days} д")
                           + $" ({bill.date.ToLocalTime():dd.MM})" + (bill.provider != "" ? $" · {bill.provider}" : "");
                billLevel = left < TimeSpan.Zero || days <= 3 ? "crit" : days <= 7 ? "warn" : "ok";
                billShort = $"оплата {bill.date.ToLocalTime():dd.MM} · " + (left < TimeSpan.Zero ? "просрочена" : days <= 0 ? "сегодня" : $"{days} д");
            }

            nodes.Add(new NodeRow(
                name, J.S(n, "countryCode"),
                connected ? "В сети" : "Не в сети",
                xrayOk ? $"xray {(int)t.TotalDays}д {t.Hours}ч {t.Minutes}м" : "xray остановлен",
                cpus > 0 ? $"{cpus} vCPU" : "—",
                total > 0 ? $"{J.Bytes(used)} / {J.Bytes(total)}" : "—",
                total > 0 ? $"{memPct * 100:0}%" : "", memPct, memLevel,
                load,
                rx > 0 || tx > 0 ? $"↓ {J.Compact(rx)}/с" : "",
                rx > 0 || tx > 0 ? $"↑ {J.Compact(tx)}/с" : "",
                trafficText, hasLimit, tPct, tLevel,
                (int)J.N(n, "usersOnline"), connected, xrayOk, J.S(n, "address"), NodeUuid: uuid,
                BillingText: billText, BillingLevel: billLevel, BillingShort: billShort,
                NodeVersion: J.FindS(n, "nodeVersion"), XrayVersion: J.FindS(n, "xrayVersion")));
        }

        var users = new List<UserRow>();
        foreach (var u in J.Items(ud.RootElement, "users"))
        {
            double traffic = J.N(u, "userTraffic", "usedTrafficBytes");
            if (traffic == 0) traffic = J.N(u, "usedTrafficBytes");
            double limit = J.N(u, "trafficLimitBytes");
            bool hasLimit = limit > 0;
            double pct = hasLimit ? traffic / limit : 0;
            string level = pct >= 0.95 ? "crit" : pct >= 0.8 ? "warn" : "ok";

            var uuid = J.S(u, "userTraffic", "lastConnectedNodeUuid");
            if (uuid == "") uuid = J.S(u, "lastConnectedNodeUuid");
            var onlineAt = J.S(u, "userTraffic", "onlineAt");
            if (onlineAt == "") onlineAt = J.S(u, "onlineAt");

            bool online = false; string last = "—"; DateTimeOffset? seen = null;
            if (DateTimeOffset.TryParse(onlineAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts))
            {
                seen = ts;
                online = (Api.Now - ts).TotalSeconds < s.OnlineWindowSec;
                last = online ? "сейчас" : ts.ToLocalTime().ToString("dd.MM HH:mm");
            }

            string note = "", noteLevel = "";
            if (DateTimeOffset.TryParse(J.S(u, "expireAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var exp))
            {
                var left = exp - Api.Now;
                if (left < TimeSpan.Zero) { note = "истёк"; noteLevel = "crit"; }
                else if (left.TotalDays <= 7)
                {
                    note = left.TotalDays >= 1 ? $"ещё {(int)left.TotalDays} д" : $"ещё {Math.Max(1, (int)left.TotalHours)} ч";
                    noteLevel = left.TotalDays <= 3 ? "crit" : "warn";
                }
            }

            users.Add(new UserRow(
                J.S(u, "username"), J.S(u, "status"),
                hasLimit ? $"{J.Bytes(traffic)} / {J.Bytes(limit)}" : J.Bytes(traffic),
                names.GetValueOrDefault(uuid, "—"), last, online, countries.GetValueOrDefault(uuid, ""),
                traffic, seen, hasLimit, Math.Min(1, pct), level, note, noteLevel, J.S(u, "subscriptionUrl"),
                UserId: J.S(u, "id"), UserUuid: J.S(u, "uuid"), Raw: u.GetRawText(), DeviceLimit: (int)J.N(u, "hwidDeviceLimit")));
        }
        users = users.OrderByDescending(x => x.IsOnline).ThenBy(x => x.Username).ToList();
        return new Snapshot(users, nodes, DateTime.Now);
    }
}

