using RemnawaveMonitor;

int failed = 0, total = 0;
void Check(string name, bool ok)
{
    total++;
    if (ok) return;
    failed++;
    Console.WriteLine("ОШИБКА: " + name);
}

// ---- тихие часы ----
Check("диапазон через полночь", QuietFmt.TryParseRanges("23-8", out var h, out _) && h.Count == 9 && h.Contains(23) && h.Contains(7) && !h.Contains(8));
Check("мусор отклоняется", !QuietFmt.TryParseRanges("23-8, abc", out _, out var bad) && bad == "abc");
Check("мягкий разбор .env", QuietFmt.TryParseRanges("abc,13", out var soft, out _, lenient: true) && soft.SetEquals(new[] { 13 }));
Check("показ", QuietFmt.Display(h) == "23:00–08:00");
Check("туда и обратно", QuietFmt.TryParseRanges(QuietFmt.Edit(h), out var back, out _) && back.SetEquals(h));
Check("сутки целиком", QuietFmt.TryParseRanges(QuietFmt.Edit(Enumerable.Range(0, 24)), out var all, out _) && all.Count == 24);
Check("время", QuietFmt.TryParseTime("8.00", out var t) && t == TimeSpan.FromHours(8) && !QuietFmt.TryParseTime("25:00", out _));

// ---- настройки бота переживают сохранение ----
var cfg = new BotConfig();
var s = cfg.ToSettings();
s.StatusNames = "Aeza_SWE=Швеция №1;Hostoff_NL=-";
s.PayPlans = "1:150,3:400";
s.PayDetails = "карта\nи телефон";
s.QuietHours = new() { 23, 0, 1 };
s.Observers = "123:nodes,billing";
s.CheckIntervalMin = 60;
cfg.Apply(s);
var again = new BotConfig();
again.Apply(cfg.ToSettings());
Check("названия нод", again.StatusNames["aeza_swe"] == "Швеция №1" && again.StatusNames["Hostoff_NL"] == "-");
Check("тарифы", again.PayPlans.Count == 2 && again.PayPlans.Any(p => p.months == 3 && p.price == 400));
Check("реквизиты", again.PayDetails == "карта\nи телефон");
Check("доп. админы", again.Observers.ContainsKey("123") && again.Observers["123"].SetEquals(new[] { "nodes", "billing" }));
Check("часы и интервал", again.QuietHours.SetEquals(new[] { 23, 0, 1 }) && again.CheckIntervalMin == 60);

// ---- состояние: перезапуск посреди подтверждения и повреждённый файл ----
var dir = Path.Combine(Path.GetTempPath(), "rw-tests-" + Guid.NewGuid().ToString("N"));
var state = new BotState();
state.Payments.Add(new Payment { Id = "a1", Status = "busy" });
state.Save(dir);
Check("busy после перезапуска снова на проверке", BotState.Load(dir).Payments.Single().Status == "sent");
File.WriteAllText(Path.Combine(dir, "state.json"), "{ битый файл");
Check("повреждённый файл: берётся копия", BotState.Load(dir).Payments.Count == 1);
Check("повреждённый файл сохранён рядом", Directory.GetFiles(dir, "state.json.bad-*").Length == 1);
Directory.Delete(dir, true);

// ---- повторное подтверждение оплаты не продлевает дважды ----
var from = new DateTimeOffset(2027, 1, 10, 0, 0, 0, TimeSpan.Zero);
Check("уже продлено", Payment.AlreadyExtended(from.AddMonths(1), from, 1));
Check("ещё не продлено", !Payment.AlreadyExtended(from, from, 1));
Check("продлено меньше оплаченного", !Payment.AlreadyExtended(from.AddMonths(1), from, 3));
Check("срок неизвестен", !Payment.AlreadyExtended(null, from, 1));

// ---- пользователи панели: больше одной страницы ----
var merged = Api.MergeUserPages(new[]
{
    """{"response":{"total":3,"users":[{"uuid":"1"},{"uuid":"2"}]}}""",
    """{"response":{"total":3,"users":[{"uuid":"3"}]}}""",
});
using (var doc = System.Text.Json.JsonDocument.Parse(merged))
    Check("страницы склеены", doc.RootElement.GetProperty("response").GetProperty("users").GetArrayLength() == 3);

// ---- вывод проверки из РФ ----
CheckHost.Result Res(params bool[] ok) => new("x:443", ok.Select((o, i) => new CheckHost.Point("n" + i, "c" + i, o, 10, o ? "" : "timeout")).ToList(), "");
Check("доступен", CheckHost.Verdict(Res(true, true), true).level == "ok");
Check("частично", CheckHost.Verdict(Res(true, false), true).level == "warn");
Check("недоступен", CheckHost.Verdict(Res(false, false), true).level == "bad");

Console.WriteLine(failed == 0 ? $"Все проверки пройдены: {total}" : $"Не пройдено: {failed} из {total}");
return failed == 0 ? 0 : 1;
