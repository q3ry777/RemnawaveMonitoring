using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RemnawaveMonitor;

// Telegram: long polling (сообщения и нажатия inline-кнопок) и очередь отправки с повтором, если API недоступен.
// Кто пишет и что ему отвечать — решает Bot.
public class Telegram
{
    readonly BotConfig _cfg;
    readonly HttpClient _http;
    readonly ConcurrentQueue<Outgoing> _queue = new();
    readonly SemaphoreSlim _signal = new(0);
    readonly DateTime _startedUtc = DateTime.UtcNow;
    long _offset;

    record Outgoing(string Chat, string Text, string? Markup, byte[]? Photo, DateTime At, string? FromChat = null, long MessageId = 0);

    // (чат, текст, id сообщения, есть ли вложение — фото/файл) — входящее сообщение;
    // (чат, id нажатия, данные кнопки) — нажатие inline-кнопки
    // + имя отправителя «Имя Фамилия (@ник)» и текст сообщения, на которое ответили (reply), если есть
    public Func<string, string, long, bool, string, string, Task>? OnMessage;
    public Func<string, string, string, long, Task>? OnCallback;   // + id сообщения с кнопкой (чтобы его обновить)

    // file_id вложения последнего принятого сообщения (фото или картинка-файл); пусто, если вложения нет.
    // Сообщения обрабатываются по одному, поэтому значение не перетирается, пока обработчик работает
    public string CurrentFile = "";

    static string FileIdOf(JsonElement m)
    {
        if (m.TryGetProperty("photo", out var ph) && ph.ValueKind == JsonValueKind.Array && ph.GetArrayLength() > 0)
            return J.S(ph[ph.GetArrayLength() - 1], "file_id");
        if (m.TryGetProperty("document", out var doc) && J.S(doc, "mime_type").StartsWith("image/")) return J.S(doc, "file_id");
        return "";
    }

    // Скачать файл по file_id (скриншот оплаты): байты и тип картинки; null — не вышло
    public async Task<(byte[] data, string type)?> DownloadFileAsync(string fileId)
    {
        try
        {
            using var r = await _http.GetAsync(Url("getFile") + "?file_id=" + Uri.EscapeDataString(fileId));
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            var path = J.S(doc.RootElement, "result", "file_path");
            if (path == "") return null;
            var bytes = await _http.GetByteArrayAsync($"https://api.telegram.org/file/bot{_cfg.BotToken}/{path}");
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            return (bytes, ext == ".png" ? "image/png" : ext == ".webp" ? "image/webp" : ext == ".gif" ? "image/gif" : "image/jpeg");
        }
        catch (Exception ex) { Log.Write("скачивание файла: " + ex.Message); return null; }
    }

    public static readonly (string cmd, string desc)[] AdminCommands =
    {
        ("status", "сводка"), ("nodes", "подробности по нодам"), ("users", "кто сейчас онлайн"),
        ("problems", "активные проблемы"), ("version", "версии панели и нод"),
        ("dnd", "не беспокоить: /dnd 08:00 или /dnd off"), ("my", "мои подписки"), ("payments", "оплаты"), ("botusers", "кто из пользователей подключил бота"), ("check", "доступность из РФ: /check IP:порт"), ("settings", "настройки бота"), ("svc", "статус сервиса, как его видят пользователи"), ("hide", "скрыть сбой ноды из статуса"), ("broadcast", "рассылка: /broadcast текст"), ("help", "список команд"),
    };

    public Telegram(BotConfig cfg)
    {
        _cfg = cfg;
        var handler = new HttpClientHandler();
        if (cfg.Proxy != "")
        {
            try { handler.Proxy = new WebProxy(cfg.Proxy); handler.UseProxy = true; }
            catch (Exception ex) { Log.Write("TELEGRAM_PROXY не разобран: " + ex.Message); }
        }
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
    }

    string Url(string method) => $"{_cfg.TelegramApi.TrimEnd('/')}/bot{_cfg.BotToken}/{method}";

    // Постоянная клавиатура внизу чата
    public static string Keyboard(params string[][] rows) => JsonSerializer.Serialize(new
    {
        keyboard = rows,
        is_persistent = true,
        resize_keyboard = true,
        input_field_placeholder = "Выберите команду…",
    });

    // Кнопки под сообщением: (текст, данные)
    public static string Inline(IEnumerable<(string text, string data)> buttons, int perRow = 2) => JsonSerializer.Serialize(new
    {
        inline_keyboard = buttons.Select((b, i) => (b, i)).GroupBy(x => x.i / perRow)
            .Select(g => g.Select(x => new { text = x.b.text, callback_data = x.b.data }).ToArray()).ToArray(),
    });

    // Кнопки под сообщением по строкам
    public static string InlineRows(IEnumerable<(string text, string data)[]> rows) => JsonSerializer.Serialize(new
    {
        inline_keyboard = rows.Select(r => r.Select(b => new { text = b.text, callback_data = b.data }).ToArray()).ToArray(),
    });

    public void Send(string chat, string text, string? markup)
    {
        if (text.Length > 3900) text = text[..3900] + "\n…";
        _queue.Enqueue(new Outgoing(chat, text, markup, null, DateTime.Now));
        _signal.Release();
    }

    public void SendPhoto(string chat, byte[] png, string caption, string? markup)
    {
        if (caption.Length > 1000) caption = caption[..1000] + "…";
        _queue.Enqueue(new Outgoing(chat, caption, markup, png, DateTime.Now));
        _signal.Release();
    }

    // Копия сообщения (например, скриншот оплаты) в другой чат — с подписью и кнопками
    public void Copy(string toChat, string fromChat, long messageId, string caption, string? markup)
    {
        if (caption.Length > 1000) caption = caption[..1000] + "…";
        _queue.Enqueue(new Outgoing(toChat, caption, markup, null, DateTime.Now, fromChat, messageId));
        _signal.Release();
    }

    // Изменить текст и кнопки уже отправленного сообщения (сразу, без очереди)
    public async Task EditAsync(string chat, long messageId, string text, string? markup)
    {
        try
        {
            var fields = new Dictionary<string, string> { ["chat_id"] = chat, ["message_id"] = messageId.ToString(), ["text"] = text };
            if (markup != null) fields["reply_markup"] = markup;
            using var content = new FormUrlEncodedContent(fields);
            using var res = await _http.PostAsync(Url("editMessageText"), content);
            if (!res.IsSuccessStatusCode && !(await res.Content.ReadAsStringAsync()).Contains("not modified"))
                Send(chat, text, markup);   // не вышло изменить — новым сообщением
        }
        catch { Send(chat, text, markup); }
    }

    // Кнопка меню бота открывает мини-приложение (по умолчанию для всех чатов)
    public async Task SetMenuButtonAsync(string url, string text)
    {
        try
        {
            var json = JsonSerializer.Serialize(new { menu_button = new { type = "web_app", text, web_app = new { url } } });
            using var res = await _http.PostAsync(Url("setChatMenuButton"), new StringContent(json, Encoding.UTF8, "application/json"));
            if (!res.IsSuccessStatusCode) Log.Write("мини-приложение: кнопка меню не поставлена: " + await res.Content.ReadAsStringAsync());
        }
        catch (Exception ex) { Log.Write("мини-приложение: кнопка меню: " + ex.Message); }
    }

    public async Task AnswerCallbackAsync(string id, string text = "")
    {
        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["callback_query_id"] = id, ["text"] = text });
            using var res = await _http.PostAsync(Url("answerCallbackQuery"), content);
        }
        catch { }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        await RegisterCommandsAsync();
        var sender = Task.Run(() => SendLoopAsync(ct), ct);
        while (!ct.IsCancellationRequested)
        {
            try { await PollAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Log.Write("telegram: " + ex.Message);
                try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
            }
        }
        await sender;
    }

    // Меню «/» — только для админов; остальным Telegram показывает пустой список
    async Task RegisterCommandsAsync()
    {
        try
        {
            foreach (var chat in _cfg.AllAdminChats)
            {
                var json = JsonSerializer.Serialize(new
                {
                    commands = AdminCommands.Select(c => new { command = c.cmd, description = c.desc }),
                    scope = new { type = "chat", chat_id = long.TryParse(chat, out var id) ? id : 0 },
                });
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var res = await _http.PostAsync(Url("setMyCommands"), content);
                if (!res.IsSuccessStatusCode) Log.Write("setMyCommands: " + await Describe(res));
            }
            var user = JsonSerializer.Serialize(new { commands = new[] { new { command = "my", description = "мои подписки" }, new { command = "pay", description = "продлить подписку" } } });
            using var c2 = new StringContent(user, Encoding.UTF8, "application/json");
            using var r2 = await _http.PostAsync(Url("setMyCommands"), c2);
        }
        catch (Exception ex) { Log.Write("setMyCommands: " + ex.Message); }
    }

    static async Task<string> Describe(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        try
        {
            using var d = JsonDocument.Parse(body);
            var t = J.S(d.RootElement, "description");
            if (t != "") return $"{(int)res.StatusCode} {t}";
        }
        catch { }
        return ((int)res.StatusCode).ToString();
    }

    async Task SendLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await _signal.WaitAsync(TimeSpan.FromSeconds(10), ct); }
            catch (OperationCanceledException) { return; }
            object? failing = null;
            int fails = 0;
            while (_queue.TryPeek(out var m))
            {
                if (DateTime.Now - m.At > TimeSpan.FromMinutes(30)) { _queue.TryDequeue(out _); continue; }   // устаревшее не шлём
                bool done;
                int pause = 5;
                bool limited = false;
                try
                {
                    HttpResponseMessage res;
                    if (m.FromChat != null)
                    {
                        var fields = new Dictionary<string, string>
                            { ["chat_id"] = m.Chat, ["from_chat_id"] = m.FromChat, ["message_id"] = m.MessageId.ToString(), ["caption"] = m.Text };
                        if (m.Markup != null) fields["reply_markup"] = m.Markup;
                        using var content = new FormUrlEncodedContent(fields);
                        res = await _http.PostAsync(Url("copyMessage"), content, ct);
                    }
                    else if (m.Photo != null)
                    {
                        using var form = new MultipartFormDataContent
                        {
                            { new StringContent(m.Chat), "chat_id" },
                            { new StringContent(m.Text), "caption" },
                            { new ByteArrayContent(m.Photo), "photo", "qr.png" },
                        };
                        if (m.Markup != null) form.Add(new StringContent(m.Markup), "reply_markup");
                        res = await _http.PostAsync(Url("sendPhoto"), form, ct);
                    }
                    else
                    {
                        var fields = new Dictionary<string, string> { ["chat_id"] = m.Chat, ["text"] = m.Text, ["disable_web_page_preview"] = "true" };
                        if (m.Markup != null) fields["reply_markup"] = m.Markup;
                        using var content = new FormUrlEncodedContent(fields);
                        res = await _http.PostAsync(Url("sendMessage"), content, ct);
                    }
                    using (res)
                    {
                        int code = (int)res.StatusCode;
                        if (!res.IsSuccessStatusCode) Log.Write($"отправка в {m.Chat}: " + await Describe(res));
                        if (code == 429)
                        {   // Telegram сам говорит, сколько ждать
                            limited = true;
                            try
                            {
                                using var d = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                                pause = Math.Clamp((int)J.N(d.RootElement, "parameters", "retry_after"), 1, 120);
                            }
                            catch (JsonException) { }
                        }
                        done = code < 500 && code != 429;   // ошибки настройки и «бот заблокирован» (4xx) не повторяем
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { Log.Write("отправка: " + ex.Message); done = false; }
                if (!done)
                {
                    if (!ReferenceEquals(failing, m)) { failing = m; fails = 0; }
                    if (!limited && ++fails >= 6) { Log.Write($"отправка в {m.Chat}: не вышло за {fails} попыток, сообщение пропущено"); _queue.TryDequeue(out _); continue; }
                    try { await Task.Delay(pause * 1000, ct); } catch (OperationCanceledException) { return; }
                    continue;
                }
                _queue.TryDequeue(out _);
                await Task.Delay(40, ct);   // не упираться в лимиты Telegram при рассылке
            }
        }
    }

    async Task PollAsync(CancellationToken ct)
    {
        var url = Url("getUpdates") + "?timeout=50&allowed_updates=" + Uri.EscapeDataString("[\"message\",\"callback_query\"]")
                  + (_offset > 0 ? $"&offset={_offset}" : "");
        using var res = await _http.GetAsync(url, ct);
        if (!res.IsSuccessStatusCode)
        {
            var why = await Describe(res);
            Log.Write("getUpdates: " + why);
            // 409 — этим ботом пользуется кто-то ещё (например, старая версия программы на ПК с включённым Telegram)
            await Task.Delay(why.StartsWith("409") ? 30000 : 5000, ct);
            return;
        }
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("result", out var arr) || arr.ValueKind != JsonValueKind.Array) return;

        foreach (var u in arr.EnumerateArray())
        {
            long id = u.GetProperty("update_id").GetInt64();
            _offset = Math.Max(_offset, id + 1);
            try
            {
                if (u.TryGetProperty("callback_query", out var cb))
                {
                    var chat = J.S(cb, "message", "chat", "id");
                    if (chat == "") chat = J.S(cb, "from", "id");
                    long.TryParse(J.S(cb, "message", "message_id"), out var cbMsg);
                    if (OnCallback != null) await OnCallback(chat, J.S(cb, "id"), J.S(cb, "data"), cbMsg);
                    continue;
                }
                if (!u.TryGetProperty("message", out var m) || !m.TryGetProperty("chat", out var chatEl)) continue;
                if (J.S(chatEl, "type") is var type && type != "" && type != "private" && !_cfg.AllAdminChats.Contains(J.S(chatEl, "id"))) continue;   // группы — только админские
                // сообщения, отправленные задолго до запуска бота, не выполняем
                if (m.TryGetProperty("date", out var dt) && DateTimeOffset.FromUnixTimeSeconds(dt.GetInt64()).UtcDateTime < _startedUtc.AddMinutes(-2)) continue;
                var raw = (J.S(m, "text") is { Length: > 0 } tx ? tx : J.S(m, "caption")).Trim();
                bool media = new[] { "photo", "document", "video", "voice", "audio", "video_note", "sticker", "animation" }.Any(k => m.TryGetProperty(k, out _));
                var replyTo = m.TryGetProperty("reply_to_message", out var rt) ? (J.S(rt, "text") is { Length: > 0 } rtt ? rtt : J.S(rt, "caption")) : "";
                if ((raw == "" && !media) || OnMessage == null) continue;
                var from = m.TryGetProperty("from", out var f) ? f : chatEl;
                var who = string.Join(" ", new[] { J.S(from, "first_name"), J.S(from, "last_name") }.Where(x => x != ""))
                          + (J.S(from, "username") is { Length: > 0 } nick ? $" (@{nick})" : "");
                CurrentFile = FileIdOf(m);
                await OnMessage(J.S(chatEl, "id"), raw, m.TryGetProperty("message_id", out var mid) ? mid.GetInt64() : 0, media, who.Trim(), replyTo);
            }
            catch (Exception ex) { Log.Write("обработка сообщения: " + ex.Message); }
        }
    }
}
