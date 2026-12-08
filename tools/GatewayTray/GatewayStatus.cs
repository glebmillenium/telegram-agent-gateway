using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace GatewayTray;

internal enum GatewayCommand { Start, Stop, Restart }
internal enum TaskState { Unknown, Disabled, Queued, Ready, Running }

internal sealed record GatewaySnapshot(TaskState Task, bool Healthy, bool Occupied, string Metrics)
{
    internal bool CanStart => Task == TaskState.Ready && !Healthy && !Occupied;
    internal bool CanStop => Task == TaskState.Running;
    internal string Label => (Task, Healthy, Occupied) switch
    {
        (TaskState.Queued, _, _) => "запуск ожидает",
        (TaskState.Running, true, _) => "работает",
        (TaskState.Running, false, _) => "процесс активен, API не отвечает",
        (TaskState.Unknown, true, _) => "API отвечает, планировщик недоступен",
        (TaskState.Unknown, _, _) => "состояние неизвестно",
        (TaskState.Disabled, _, _) => "задача запуска отключена",
        (_, true, _) => "работает вне задачи Windows",
        (_, _, true) => "порт или процесс занят вне задачи Windows",
        _ => "остановлен"
    };
}

internal sealed record BotRoute(string Id, string Username, string Route);

internal sealed class GatewayStatus(int port, string runtimeDirectory) : IDisposable
{
    internal string HistoryDatabase => Path.Combine(runtimeDirectory, "production", "state", "gateway-dotnet.sqlite");
    const string TaskName = "TelegramGateway-CSharp";
    readonly string executable = Path.Combine(runtimeDirectory, "bin", "Gateway.exe");
    readonly string configuration = Path.Combine(runtimeDirectory, "production", "gateway.json");
    readonly HttpClient http = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None
    }) { Timeout = TimeSpan.FromSeconds(2), MaxResponseContentBufferSize = 32768 };

    static T Scheduled<T>(Func<dynamic, T> operation)
    {
        object? service = null, folder = null, task = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service") ??
                throw new InvalidOperationException("Планировщик Windows недоступен.");
            service = Activator.CreateInstance(type) ??
                throw new InvalidOperationException("Планировщик Windows недоступен.");
            ((dynamic)service).Connect();
            folder = ((dynamic)service).GetFolder("\\");
            task = ((dynamic?)folder ?? throw new InvalidOperationException("Задача шлюза не найдена.")).GetTask(TaskName);
            return operation(task ?? throw new InvalidOperationException("Задача шлюза не найдена."));
        }
        finally
        {
            foreach (var item in new[] { task, folder, service })
                if (item != null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
        }
    }

    static TaskState ReadTask() => Scheduled(task => (TaskState)(int)task.State);

    static void ToggleTask(bool start)
    {
        Scheduled(task =>
        {
            var state = (TaskState)(int)task.State;
            if (start)
            {
                if (state != TaskState.Ready)
                    throw new InvalidOperationException("Задача Windows не готова к запуску. Второй экземпляр не запущен.");
                object? run = task.Run(null);
                if (run != null && Marshal.IsComObject(run)) Marshal.ReleaseComObject(run);
            }
            else if (state == TaskState.Running) task.Stop(0);
            return true;
        });
    }

    bool IsOccupied()
    {
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x => x.Port == port)) return true;
        foreach (var process in Process.GetProcessesByName("Gateway"))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (InvalidOperationException) { } // Already exited.
                catch (Win32Exception) { return true; } // Cannot rule out a live instance.
            }
        }
        return false;
    }

    static string? Field(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static IEnumerable<JsonElement> Items(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];

    static long Count(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;

    static long Metric(JsonElement element, string group, string state) =>
        Items(element, group).Where(x => Field(x, "state") == state).Sum(x => Count(x, "count"));

    internal async Task<GatewaySnapshot> Probe(CancellationToken cancellation)
    {
        var task = Task.Run(() =>
        {
            try { return ReadTask(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { return TaskState.Unknown; }
        }, cancellation);
        var occupied = Task.Run(() =>
        {
            try { return IsOccupied(); }
            catch (NetworkInformationException) { return true; }
        }, cancellation);

        var healthy = false;
        var metrics = "";
        try
        {
            var bytes = await http.GetByteArrayAsync($"http://127.0.0.1:{port}/health", cancellation);
            using var document = JsonDocument.Parse(bytes);
            var data = document.RootElement;
            healthy = Field(data, "runtime") == "dotnet" && Field(data, "status") == "ok";
            if (healthy)
                metrics = $"Накопленные счётчики шлюза: событий {Count(data, "events")}; " +
                    $"доставлено {Metric(data, "deliveries", "delivered")}, " +
                    $"с неизвестным исходом {Metric(data, "deliveries", "unknown")}; " +
                    $"ответов отправлено {Metric(data, "replies", "sent")}, ошибок {Metric(data, "replies", "failed")}.";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
        }
        return new GatewaySnapshot(await task, healthy, await occupied, metrics);
    }

    internal async Task Change(GatewayCommand command, CancellationToken cancellation)
    {
        var state = await Probe(cancellation);
        if (command is GatewayCommand.Stop or GatewayCommand.Restart)
        {
            if (!state.CanStop)
                throw new InvalidOperationException("Шлюз не управляется активной задачей Windows. Команда не выполнена.");
            await Task.Run(() => ToggleTask(false), cancellation);
            if (!await WaitFor(x => x.CanStart, cancellation))
                throw new InvalidOperationException("Остановка не подтверждена: процесс или порт ещё занят. Повторный запуск не выполнен.");
        }
        if (command is GatewayCommand.Start or GatewayCommand.Restart)
        {
            state = await Probe(cancellation);
            if (!state.CanStart)
                throw new InvalidOperationException("Задача, процесс или порт заняты. Второй экземпляр не запущен.");
            await Task.Run(() => ToggleTask(true), cancellation);
            if (!await WaitFor(x => x.Task == TaskState.Running && x.Healthy, cancellation))
                throw new InvalidOperationException("Команда запуска передана, но шлюз не ответил на проверку. Второй запуск не выполнен.");
        }
    }

    async Task<bool> WaitFor(Func<GatewaySnapshot, bool> condition, CancellationToken cancellation)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            await Task.Delay(350, cancellation);
            if (condition(await Probe(cancellation))) return true;
        } while (elapsed.Elapsed < TimeSpan.FromSeconds(20));
        return false;
    }

    internal IReadOnlyList<BotRoute> ReadRoutes()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(configuration));
        return Items(document.RootElement, "bots").Select(bot =>
        {
            var id = Field(bot, "id") ?? "";
            var username = Field(bot, "username") ?? "";
            var routes = Items(bot, "routes").Select(route => Field(route, "type") switch
            {
                "slack" => "Slack",
                "webhook" => "Webhook",
                _ => "Другой"
            }).Distinct();
            return new BotRoute(id, username, string.Join(", ", routes));
        }).Where(x => x.Id.Length is > 0 and <= 80 && x.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
          .ToArray();
    }

    internal async Task<string> Ping(BotRoute bot, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                WorkingDirectory = runtimeDirectory,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "call", bot.Id, "ping" }
            }
        };

        try
        {
            if (!process.Start()) return "Не проверен";
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await stderr; // Read and discard. Never render child diagnostics or environment.
            var output = await stdout;
            if (process.ExitCode != 0) return "Не отвечает";
            using var document = JsonDocument.Parse(output);
            return Field(document.RootElement, "status") == "ok"
                && string.Equals(Field(document.RootElement, "bot_reference"), bot.Username, StringComparison.OrdinalIgnoreCase)
                ? "API отвечает" : "Ответ не подтверждён";
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); } // Only the ping process we started.
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            cancellation.ThrowIfCancellationRequested();
            return "Нет ответа";
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or JsonException or InvalidOperationException)
        { return "Не проверен"; }
    }

    public void Dispose() => http.Dispose();
}
