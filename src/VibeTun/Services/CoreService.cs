using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VibeTun.Models;
using VibeTun.Utils;

namespace VibeTun.Services;

/// <summary>Управление процессом ядра sing-box: поиск, проверка, запуск, остановка, логи.</summary>
public sealed partial class CoreService : IDisposable
{
    private readonly object _sync = new();
    private readonly List<string> _recentLog = new();
    private Process? _process;
    private NekoCoreRpcClient? _rpc;
    // lxd-режим lx-форка: демон поднимается один раз и переживает отключение — переключение
    // профиля идёт через POST /admin/apply (swap инстанса без respawn процесса ядра).
    private Process? _lxd;
    private int _lxdPort;                 // admin-порт демона (0 — не поднят)
    private bool _lxdSession;             // активный сеанс запущен через lxd-apply
    private bool _lxdBroken;              // демон не поднялся — lxd-путь выключен до перезапуска приложения
    private CancellationTokenSource? _lxdLogTail;   // чтение core.log в кольцо, пока живёт lxd-сеанс
    private int _clashPort;
    private readonly SemaphoreSlim _stopGate = new(1, 1);   // остановки выполняются по одной
    // кэш проверки конфига: повторный запуск того же конфига на том же ядре check не гоняет
    private string? _checkedConfigNorm;
    private string? _checkedCorePath;
    private string? _checkedCoreVersion;

    // lxd: admin-канал демона на loopback. Apply может ждать проверку конфига в подпроцессе
    // (до 10 с) и старт инстанса — таймаут щедрый; пробы живости — короткие. Прокси в обход:
    // наш же системный прокси (127.0.0.1) иначе перехватит loopback-запросы (как в ClashApiClient).
    private static readonly HttpClient LxdHttp = CreateLxdClient(TimeSpan.FromSeconds(40));
    private static readonly HttpClient LxdProbeHttp = CreateLxdClient(TimeSpan.FromSeconds(2));

    private static HttpClient CreateLxdClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler { Proxy = null, UseProxy = false };
        return new HttpClient(handler) { Timeout = timeout };
    }

    public event Action<string>? LogReceived;
    public event Action<ConnectionState>? StateChanged;

    public ConnectionState State { get; private set; } = ConnectionState.Stopped;
    public CoreInfo Info { get; private set; } = CoreInfo.Empty;
    public int ClashApiPort => _clashPort;
    public bool IsRunning => State is ConnectionState.Running or ConnectionState.Starting;
    public IReadOnlyList<string> RecentLog => _recentLog;

    /// <summary>
    /// Профиль и параметры локального входа ядра в момент последнего запуска. Нужны LatencyService:
    /// при активном TUN прямой TCP-коннект до публичного IP перехватывается локальным
    /// стеком туннеля и «успевает» за ~1 мс (рукопожатие отвечает сам туннель), поэтому
    /// замер идёт через этот вход: CONNECT и HTTP-запрос к тестовому хосту через текущий прокси.
    /// </summary>
    public string? ConnectedProfileId { get; set; }
    public bool TunActive { get; set; }
    public string LocalListenAddress { get; set; } = "127.0.0.1";
    public int LocalListenPort { get; set; }

    [GeneratedRegex(@"(?<maj>\d+)\.(?<min>\d+)\.(?<pat>\d+)")]
    private static partial Regex VersionRegex();

    /// <summary>Значение «interface_name» TUN-адаптера, которое выставляет SingBoxConfigBuilder (VibeTun-*).</summary>
    [GeneratedRegex("\"interface_name\"\\s*:\\s*\"(?<name>VibeTun-[^\"]*)\"")]
    private static partial Regex TunAdapterNameRegex();

    /// <summary>
    /// Build-теги, которых нет в официальном sing-box: по ним узнаём форк
    /// (shtorm-7/sing-box-extended и подобные) даже если в строке версии нет слова «extended»
    /// — например, когда ядро собрано пользователем вручную.
    /// </summary>
    private static readonly string[] ExtendedTagMarkers =
    {
        "with_manager", "with_admin_panel", "with_masque", "with_mtproxy", "with_sudoku",
        "with_snell", "with_trusttunnel", "with_call", "with_awg"
    };

    // Ключи из examples/wireguard расширенной сборки: нужны только для проверки ядра, трафик никуда не идёт.
    private const string ProbePrivateKey = "QGg8AFRn6qKfTB7cT3FWH1WGx3np+OKzlNuQUrqIBmI=";
    private const string ProbePublicKey = "3nk7jdnkcL95Fc/z+GCiH7jOovEKhFkLIGPT+U/uLEQ=";

    private string? _probedPath;

    // ------------------------------------------------------------------ detect
    public async Task<CoreInfo> DetectAsync(string? overridePath = null, CoreFlavor? preferFlavor = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(overridePath)) candidates.Add(overridePath!);

        // Сначала — ядро выбранного варианта, затем второе (встроенные распаковываются в CoreDir)
        if (preferFlavor == CoreFlavor.SingBoxExtended)
        {
            candidates.Add(AppPaths.CoreExtendedBinary);
            candidates.Add(AppPaths.CoreBinary);
        }
        else if (preferFlavor == CoreFlavor.SingBox)
        {
            candidates.Add(AppPaths.CoreBinary);
            candidates.Add(AppPaths.CoreExtendedBinary);
        }
        else
        {
            candidates.Add(AppPaths.CoreBinary);
            candidates.Add(AppPaths.CoreExtendedBinary);
        }

        var local = Path.Combine(AppContext.BaseDirectory, "sing-box.exe");
        candidates.Add(local);

        foreach (var dir in new[] { AppPaths.CoreDir, AppPaths.DataRoot })
        {
            try
            {
                if (Directory.Exists(dir))
                    candidates.AddRange(Directory.EnumerateFiles(dir, "sing-box*.exe", SearchOption.AllDirectories));
            }
            catch { /* ignore */ }
        }

        foreach (var path in candidates.Distinct())
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            var info = await ReadVersionAsync(path);
            if (info is not null)
            {
                Info = info;
                _lxdBroken = false;   // новое ядро — даём lxd-пути ещё один шанс
                return info;
            }
        }

        Info = CoreInfo.Empty;
        return Info;
    }

    private async Task<CoreInfo?> ReadVersionAsync(string path)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                Arguments = "version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = await p.StandardOutput.ReadToEndAsync();
            output += await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();

            if (string.IsNullOrWhiteSpace(output)) return null;

            var match = VersionRegex().Match(output);
            var info = new CoreInfo
            {
                Path = path,
                Version = output.Split('\n').FirstOrDefault(l => l.Contains("sing-box version"))?.Trim() ?? output.Trim(),
                Exists = true,
                IsExtended = LooksExtended(output, path)
            };
            if (match.Success)
            {
                info.VersionMajor = int.Parse(match.Groups["maj"].Value);
                info.VersionMinor = int.Parse(match.Groups["min"].Value);
                info.VersionPatch = int.Parse(match.Groups["pat"].Value);
            }

            info.SupportsModernRules = info.VersionMajor > 1 ||
                                       (info.VersionMajor == 1 && info.VersionMinor >= 11);
            info.SupportsEndpoints = info.SupportsModernRules;
            // Баннер nekobox_core («sing-box: … NekoBox: …» печатается до любых подкоманд):
            // такое ядро умеет gRPC-режим «nekobox --token --port».
            info.SupportsNekoRpc = output.Contains("NekoBox:", StringComparison.Ordinal);
            // lx-форк: подкоманда lxd (admin REST, смена конфига без перезапуска процесса).
            // Старое ядро печатает «unknown command» — тогда остаётся обычный запуск.
            info.SupportsLxd = await ProbeLxdAsync(path);
            // Обфускацию AmneziaWG понимают только расширенные сборки (блок "amnezia" в эндпоинте).
            // Это предварительная оценка по строке версии и build-тегам; точный ответ даёт
            // ProbeAmneziaSupportAsync(), который вызывается перед запуском AmneziaWG-профиля.
            info.SupportsAmnezia = info.IsExtended;
            info.SupportsAwgTrailers = false;
            info.SupportsAwgEndpoint = false;
            info.AmneziaProbed = null;
            info.AwgTrailersProbed = null;
            info.EndpointError = null;
            // откуда этот файл: релиз GitHub (какой репозиторий), вшитая копия, архив пользователя
            info.Source = CoreSourceStore.Find(path);
            return info;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Умеет ли ядро подкоманду <c>lxd</c> (Leadaxe/sing-box-lx): печатает usage со
    /// <c>--state-dir</c>. Старые бинарники отвечают «unknown command» — тогда остаётся
    /// обычный путь запуска. Проба дешёвая и ничего не ломает при сбое.
    /// </summary>
    private static async Task<bool> ProbeLxdAsync(string path)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                Arguments = "lxd --help",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            var output = await p.StandardOutput.ReadToEndAsync();
            output += await p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(); } catch { /* ignore */ }
                return false;
            }
            return output.Contains("state-dir", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Похоже ли ядро на расширенный форк: sing-box-extended (shtorm-7), sing-box-lx (в версии
    /// видно «-lx.NN»), форк Amnezia (hoaxisr/amnezia-box, в версии видно «-awgm.NN») и подобные.
    /// </summary>
    private static bool LooksExtended(string output, string path)
    {
        var fileName = Path.GetFileName(path);
        if (fileName.Contains("extended", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("amnezia", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("-lx", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("awg", StringComparison.OrdinalIgnoreCase)) return true;

        var lines = output.Split('\n');
        var version = lines.FirstOrDefault(l => l.Contains("sing-box version", StringComparison.OrdinalIgnoreCase)) ?? "";
        if (version.Contains("extended", StringComparison.OrdinalIgnoreCase) ||
            version.Contains("amnezia", StringComparison.OrdinalIgnoreCase) ||
            version.Contains("-lx", StringComparison.OrdinalIgnoreCase) ||
            version.Contains("awg", StringComparison.OrdinalIgnoreCase)) return true;

        var tags = lines.FirstOrDefault(l => l.StartsWith("Tags:", StringComparison.OrdinalIgnoreCase)) ?? "";
        return tags.Length > 0 && ExtendedTagMarkers.Any(t => tags.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------- проверка AmneziaWG
    /// <summary>
    /// Живая проверка: понимает ли установленное ядро блок <c>amnezia</c> у эндпоинта WireGuard.
    ///
    /// sing-box молча игнорирует неизвестные поля, поэтому «конфиг прошёл check» НЕ означает поддержку —
    /// спрашиваем наоборот: кладём в <c>jc</c> заведомо неподходящее значение. Знакомое поле ядро
    /// попытается разобрать и вернёт ошибку разбора, незнакомое — пропустит, и check пройдёт.
    ///
    /// Возвращает <c>null</c>, если однозначный вывод сделать не удалось (тогда остаёмся на эвристике
    /// по строке версии).
    /// </summary>
    public async Task<bool?> ProbeAmneziaSupportAsync(bool force = false)
    {
        if (!Info.Exists) return null;
        if (!force && _probedPath == Info.Path && Info.AmneziaProbed is not null) return Info.AmneziaProbed;

        _probedPath = Info.Path;
        Info.AmneziaProbed = null;
        Info.AwgTrailersProbed = null;
        Info.SupportsAwgTrailers = false;
        Info.SupportsAwgEndpoint = false;
        Info.SupportsAwgFlat = false;

        // Эндпоинты появились в sing-box 1.11; в более старых ядрах AmneziaWG не бывает в принципе.
        if (!Info.SupportsEndpoints)
        {
            Info.SupportsAmnezia = false;
            Info.AmneziaProbed = false;
            Info.EndpointError = L.T("S0297");
            return false;
        }

        // Аварийный переключатель: если автоопределение схемы ошиблось, её можно задать файлом.
        var forced = SchemaOverride();
        if (forced is not null)
        {
            Info.SupportsAmnezia = forced is not "endpoint";
            Info.SupportsAwgFlat = forced == "flat";
            Info.SupportsAwgEndpoint = forced == "endpoint";
            Info.SupportsAwgTrailers = forced is "flat" or "endpoint";
            Info.IsExtended = true;
            Info.AmneziaProbed = true;
            Info.AwgTrailersProbed = true;
            Info.EndpointError = null;
            AppendLog(L.F("S0298", forced));
            return true;
        }

        // 1) sing-box-lx: параметры обфускации лежат плоско в самом эндпоинте wireguard.
        //    Это единственная схема с готовыми Windows-сборками, передающая AWG 3.1 целиком,
        //    поэтому пробуем её первой.
        if (await ProbeAwgFlatAsync()) return true;

        // 2) Форк Amnezia (hoaxisr/amnezia-box): отдельный эндпоинт type:"awg" с плоскими
        //    параметрами обфускации — он тоже передаёт random_trailers/disable_cookies,
        //    но готовые сборки у него только под Linux. У других ядер такого типа эндпоинта
        //    нет, проверка не пройдёт, и мы пойдём дальше — к вложенному блоку amnezia.
        if (await ProbeAwgEndpointAsync()) return true;

        // 3) базовый эндпоинт wireguard — работает ли WireGuard в этом ядре вообще
        var baseline = await RunCheckAsync(ProbeConfig(null));
        if (!baseline.Ok)
        {
            // Однозначного вывода об обфускации здесь нет (ядро могло не собрать эндпоинт по своей
            // причине) — запоминаем диагноз и оставляем оценку по строке версии.
            Info.EndpointError = FirstLine(baseline.Message);
            AppendLog(L.T("S0299") + Info.EndpointError);
            return null;
        }

        Info.EndpointError = null;

        // 4) тот же эндпоинт + amnezia.jc с неверным типом
        var probe = await RunCheckAsync(ProbeConfig("\"amnezia\":{\"jc\":[1,2]}"));
        if (probe.Ok)
        {
            // поле не знакомо ядру — обфускации нет
            Info.SupportsAmnezia = false;
            Info.AmneziaProbed = false;
            Info.AwgTrailersProbed = false;
            AppendLog(L.T("S0300") +
                      L.T("S0301"));
            return false;
        }

        var message = probe.Message ?? "";
        var unknownField = message.Contains("unknown field", StringComparison.OrdinalIgnoreCase);
        var aboutAmnezia = message.Contains("amnezia", StringComparison.OrdinalIgnoreCase);

        if (unknownField || !aboutAmnezia)
        {
            // ответ неоднозначен (ядро строго проверяет поля или упало по другой причине)
            AppendLog(L.T("S0302") + FirstLine(message));
            if (Info.SupportsAmnezia) await ProbeNestedAwg31Async();
            return null;
        }

        Info.SupportsAmnezia = true;
        Info.IsExtended = true;
        Info.AmneziaProbed = true;
        AppendLog(L.T("S0303"));
        await ProbeNestedAwg31Async();
        return true;
    }

    /// <summary>
    /// Ручное переопределение схемы AmneziaWG через файл <c>%LocalAppData%\VibeTun\awg-schema.txt</c>
    /// (одно слово: <c>flat</c> — параметры прямо в эндпоинте wireguard, <c>nested</c> — вложенный блок
    /// amnezia, <c>endpoint</c> — отдельный эндпоинт type="awg"). Нужно на случай, если автоопределение
    /// ошиблось: тогда ядро будет считаться поддерживающим выбранную схему без проверок, а неверный
    /// выбор проявится как понятная ошибка <c>sing-box check</c> при запуске.
    /// </summary>
    private static string? SchemaOverride()
    {
        try
        {
            var file = Path.Combine(AppPaths.DataRoot, "awg-schema.txt");
            if (!File.Exists(file)) return null;

            return File.ReadAllText(file).Trim().ToLowerInvariant() switch
            {
                "flat" => "flat",
                "nested" => "nested",
                "endpoint" => "endpoint",
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Проверка плоской схемы AmneziaWG (sing-box-lx): параметры обфускации лежат прямо в
    /// эндпоинте <c>wireguard</c>, без обёртки <c>amnezia</c>.
    ///
    /// Два шага. Первый — заведомо неверный тип у <c>random_trailers</c>: ядро, которое знает
    /// поле, упадёт на разборе, а незнающее либо молча пропустит его (check пройдёт), либо
    /// ответит «unknown field». По тексту ошибки ориентироваться нельзя — Go не всегда пишет
    /// в ней имя поля, поэтому решает второй шаг: корректный набор AWG-полей проходит только
    /// там, где они есть в схеме и где устройство собрано с тегом <c>with_awg</c>. Без тега
    /// sing-box-lx отвечает явной ошибкой «awg support not built», а не тихим откатом к
    /// обычному WireGuard — именно этот случай и надо отсечь.
    /// </summary>
    private async Task<bool> ProbeAwgFlatAsync()
    {
        var typeProbe = await RunCheckAsync(ProbeConfig("\"random_trailers\":\"probe\""));
        if (typeProbe.Ok) return false;   // поле неизвестно и проигнорировано — это не sing-box-lx

        var buildProbe = await RunCheckAsync(ProbeConfig("\"jc\":3,\"s1\":44,\"random_trailers\":true"));
        if (!buildProbe.Ok)
        {
            AppendLog(L.T("S0304") + FirstLine(buildProbe.Message));
            return false;
        }

        Info.SupportsAwgFlat = true;
        Info.SupportsAwgTrailers = true;
        Info.SupportsAmnezia = true;
        Info.IsExtended = true;
        Info.AmneziaProbed = true;
        Info.AwgTrailersProbed = true;
        Info.EndpointError = null;
        AppendLog(L.T("S0305"));
        return true;
    }

    /// <summary>
    /// Проверка эндпоинта <c>type: "awg"</c> — схемы форка Amnezia. Проверка положительная:
    /// тестовый конфиг корректен целиком, поэтому «check прошёл» и означает, что ядро знает
    /// этот тип эндпоинта. Следом тем же приёмом (заведомо неверный тип у знакомого поля)
    /// выясняем, есть ли у него флаги AmneziaWG 3.1.
    /// </summary>
    private async Task<bool> ProbeAwgEndpointAsync()
    {
        var flat = await RunCheckAsync(AwgEndpointProbeConfig(null));
        if (!flat.Ok) return false;

        Info.SupportsAwgEndpoint = true;
        Info.SupportsAmnezia = true;
        Info.IsExtended = true;
        Info.AmneziaProbed = true;
        Info.EndpointError = null;

        var flags = await RunCheckAsync(AwgEndpointProbeConfig("\"random_trailers\":\"probe\""));
        var message = flags.Message ?? "";
        Info.SupportsAwgTrailers = !flags.Ok
                                   && message.Contains("random_trailers", StringComparison.OrdinalIgnoreCase)
                                   && !message.Contains("unknown field", StringComparison.OrdinalIgnoreCase);
        Info.AwgTrailersProbed = Info.SupportsAwgTrailers;

        AppendLog(Info.SupportsAwgTrailers
            ? L.T("S0306")
            : L.T("S0307") + FirstLine(message) + ").");
        return true;
    }

    /// <summary>
    /// AmneziaWG 3.1 при вложенной схеме (блок <c>amnezia</c> у эндпоинта wireguard).
    ///
    /// Библиотека wireguard-go в расширенной сборке эти ключи принимает, но в конфиг sing-box
    /// они проброшены не во всех версиях. Это не косметика: random_trailers симметричен —
    /// сторона с включённым флагом дописывает к пакетам хендшейка хвост случайной длины,
    /// а сторона с выключенным отбрасывает такой пакет как нераспознанный
    /// (wireguard-go, device/receive.go). Туннель при этом «подключён», а трафика нет.
    /// </summary>
    private async Task ProbeNestedAwg31Async()
    {
        var probe = await RunCheckAsync(ProbeConfig("\"amnezia\":{\"random_trailers\":\"probe\"}"));
        if (probe.Ok)
        {
            Info.AwgTrailersProbed = false;
            AppendLog(L.T("S0308"));
            return;
        }

        var message = probe.Message ?? "";
        var supported = message.Contains("random_trailers", StringComparison.OrdinalIgnoreCase)
                        && !message.Contains("unknown field", StringComparison.OrdinalIgnoreCase);

        Info.SupportsAwgTrailers = supported;
        Info.AwgTrailersProbed = supported;
        AppendLog(supported
            ? L.T("S0309")
            : L.T("S0310") + FirstLine(message));
    }

    /// <summary>
    /// Тестовый конфиг с эндпоинтом <c>type:"awg"</c> (форк Amnezia). Значения рабочие, трафик никуда
    /// не идёт: порт 1 на 127.0.0.1, а <c>check</c> только собирает устройство и закрывает его.
    /// </summary>
    private string AwgEndpointProbeConfig(string? extraEndpointFields)
    {
        var modernDns = Info.VersionMajor > 1 || Info.VersionMinor >= 12;
        var dns = modernDns
            ? "{\"servers\":[{\"type\":\"local\",\"tag\":\"dns-local\"}],\"final\":\"dns-local\"}"
            : "{\"servers\":[{\"tag\":\"dns-local\",\"address\":\"local\"}],\"final\":\"dns-local\"}";

        return "{\"log\":{\"level\":\"fatal\"}," +
               "\"dns\":" + dns + "," +
               "\"endpoints\":[{" +
               "\"type\":\"awg\"," +
               "\"tag\":\"probe\"," +
               "\"useIntegratedTun\":false," +
               "\"address\":[\"10.255.255.1/32\"]," +
               "\"private_key\":\"" + ProbePrivateKey + "\"," +
               "\"mtu\":1280," +
               "\"jc\":3,\"s1\":44," +
               "\"peers\":[{" +
               "\"address\":\"127.0.0.1\",\"port\":1," +
               "\"public_key\":\"" + ProbePublicKey + "\"," +
               "\"allowed_ips\":[\"0.0.0.0/0\"]" +
               "}]" +
               (string.IsNullOrEmpty(extraEndpointFields) ? "" : "," + extraEndpointFields) +
               "}]," +
               "\"outbounds\":[{\"type\":\"direct\",\"tag\":\"direct\"}]," +
               "\"route\":{\"final\":\"direct\",\"default_domain_resolver\":\"dns-local\"}}";
    }

    /// <summary>
    /// Тестовый конфиг для <c>sing-box check</c>: эндпоинт WireGuard в петлю, без запуска и без прав.
    /// Формат блока DNS зависит от версии ядра (в 1.12 он сменился).
    /// </summary>
    private string ProbeConfig(string? extraEndpointFields)
    {
        var modernDns = Info.VersionMajor > 1 || Info.VersionMinor >= 12;
        var dns = modernDns
            ? "{\"servers\":[{\"type\":\"local\",\"tag\":\"dns-local\"}],\"final\":\"dns-local\"}"
            : "{\"servers\":[{\"tag\":\"dns-local\",\"address\":\"local\"}],\"final\":\"dns-local\"}";

        return "{\"log\":{\"level\":\"fatal\"}," +
               "\"dns\":" + dns + "," +
               "\"endpoints\":[{" +
               "\"type\":\"wireguard\"," +
               "\"tag\":\"probe\"," +
               "\"address\":[\"10.255.255.1/32\"]," +
               "\"private_key\":\"" + ProbePrivateKey + "\"," +
               "\"mtu\":1280," +
               "\"peers\":[{" +
               "\"address\":\"127.0.0.1\",\"port\":1," +
               "\"public_key\":\"" + ProbePublicKey + "\"," +
               "\"allowed_ips\":[\"0.0.0.0/0\"]" +
               "}]" +
               (string.IsNullOrEmpty(extraEndpointFields) ? "" : "," + extraEndpointFields) +
               "}]," +
               "\"outbounds\":[{\"type\":\"direct\",\"tag\":\"direct\"}]," +
               "\"route\":{\"final\":\"direct\",\"default_domain_resolver\":\"dns-local\"}}";
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var line = text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "";
        line = line.Trim();
        return line.Length > 400 ? line[..400] + "…" : line;
    }

    // --------------------------------------------- проба outbound-типов ядра
    /// <summary>
    /// Кэш пробы outbound-типов: ключ — файл ядра (путь|размер|mtime), значение — подтверждённые
    /// check'ом типы, порядок типов из <c>sing-box schema</c> и ключи их вариантов.
    /// </summary>
    private sealed class OutboundProbeCache
    {
        public string? Key { get; set; }
        public List<string>? Types { get; set; }
        public List<string>? Schema { get; set; }
        public Dictionary<string, List<string>>? Fields { get; set; }
    }

    private readonly SemaphoreSlim _outboundProbeGate = new(1, 1);

    /// <summary>
    /// Живая проба: какие outbound-типы поддерживает установленное ядро, плюс разбор
    /// <c>sing-box schema</c> (новые типы появляются в редакторе профиля без обновления приложения).
    /// Результат кэшируется в RuntimeDir/protocache.json по отпечатку бинарника ядра.
    /// Важно: вызывать только после DetectAsync (и после смены ядра), НЕ внутри его —
    /// иначе распаковка встроенных ядер будет перетирать кэш временными probe-файлами.
    /// </summary>
    public async Task ProbeOutboundTypesAsync()
    {
        if (!Info.Exists)
        {
            ProtocolRegistry.Reset();
            return;
        }

        await _outboundProbeGate.WaitAsync();
        try
        {
            var path = Info.Path;
            string key;
            try
            {
                var fi = new FileInfo(path);
                key = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            }
            catch
            {
                key = path;
            }

            var cachePath = Path.Combine(AppPaths.RuntimeDir, "protocache.json");
            var cached = Json.Read<OutboundProbeCache>(cachePath);
            if (cached is not null && string.Equals(cached.Key, key, StringComparison.Ordinal) &&
                cached.Types is not null)
            {
                ProtocolRegistry.Update(cached.Types, cached.Schema, cached.Fields);
                return;
            }

            // 1. Схема: порядок типов и разрешённые ключи вариантов (без неё — только Known-список)
            List<string>? schemaOrder = null;
            Dictionary<string, List<string>>? fields = null;
            var schemaJson = await RunSchemaAsync();
            if (schemaJson is not null)
            {
                try
                {
                    var parsed = ParseOutboundSchema(schemaJson);
                    schemaOrder = parsed.Order;
                    fields = parsed.Fields;
                }
                catch
                {
                    schemaOrder = null;
                    fields = null;
                }
            }

            // 2. Проба каждого кандидата: конфиг с одним outbound'ом; ядро без типа отвечает
            //    «unknown outbound type / not included in this build / deprecated and removed»
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (schemaOrder is not null) candidates.UnionWith(schemaOrder);
            candidates.UnionWith(ProtocolRegistry.Known);
            candidates.Add(ProtocolIds.ShadowsocksR);
            candidates.ExceptWith(ProtocolRegistry.Infra);
            candidates.Remove(ProtocolIds.MtProto);
            candidates.Remove(ProtocolIds.Tunnel);
            candidates.Remove(ProtocolIds.Wireguard);
            candidates.Remove(ProtocolIds.AmneziaWg);

            var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var type in candidates)
            {
                var probeConfig =
                    "{\"log\":{\"level\":\"fatal\"},\"outbounds\":[{\"type\":\"" + type + "\",\"tag\":\"probe\"}]}";
                var probeResult = await RunCheckAsync(probeConfig, $"probe-type-{type}.json", 10000);
                if (!probeResult.Ok && IsUnsupportedOutboundMessage(probeResult.Message)) continue;
                supported.Add(type);
            }

            // 3. wireguard/amneziawg: в современных сборках это endpoint, а не outbound —
            //    гейт по SupportsEndpoints (тот же ProbeConfig, что и для AmneziaWG)
            bool wireguardSupported;
            if (Info.SupportsEndpoints)
            {
                wireguardSupported = (await RunCheckAsync(ProbeConfig(null))).Ok;
            }
            else
            {
                var wgProbe = await RunCheckAsync(
                    "{\"log\":{\"level\":\"fatal\"},\"outbounds\":[{\"type\":\"wireguard\",\"tag\":\"probe\"}]}",
                    "probe-type-wireguard.json", 10000);
                wireguardSupported = wgProbe.Ok || !IsUnsupportedOutboundMessage(wgProbe.Message);
            }
            if (wireguardSupported)
            {
                supported.Add(ProtocolIds.Wireguard);
                supported.Add(ProtocolIds.AmneziaWg);
            }

            ProtocolRegistry.Update(supported, schemaOrder, fields);
            try
            {
                Json.Write(cachePath, new OutboundProbeCache
                {
                    Key = key,
                    Types = supported.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList(),
                    Schema = schemaOrder,
                    Fields = fields
                });
            }
            catch
            {
                /* кэш не критичен: при следующем запуске проба повторится */
            }
        }
        catch
        {
            /* не роняем UI из-за пробы: остаётся прежнее состояние реестра */
        }
        finally
        {
            _outboundProbeGate.Release();
        }
    }

    private static bool IsUnsupportedOutboundMessage(string? message) =>
        !string.IsNullOrEmpty(message) &&
        (message.Contains("unknown outbound type", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("not included in this build", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("deprecated and removed", StringComparison.OrdinalIgnoreCase));

    /// <summary>Запуск <c>sing-box schema</c>: JSON со схемой опций; null — команда недоступна/сбой.</summary>
    private async Task<string?> RunSchemaAsync(int timeoutMs = 15000)
    {
        if (!Info.Exists) return null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Info.Path,
                Arguments = "schema",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return null;
            }

            await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(2000));
            if (p.ExitCode != 0) return null;
            var stdout = await stdoutTask;
            return string.IsNullOrWhiteSpace(stdout) ? null : stdout;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Разбор <c>sing-box schema</c>: <c>$defs.Outbound.oneOf/anyOf[]</c> — варианты с
    /// дискриминатором <c>properties.type.const|enum</c>. Собирает порядок типов и ключи
    /// свойств варианта (первый встреченный вариант типа побеждает; вариант учитывается
    /// только если среди его свойств есть «tag» — признак outbound-варианта).
    /// </summary>
    private static (List<string>? Order, Dictionary<string, List<string>>? Fields) ParseOutboundSchema(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !root.TryGetProperty("$defs", out var defs) ||
            defs.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !defs.TryGetProperty("Outbound", out var outbound))
            return (null, null);

        var variants = default(System.Text.Json.JsonElement);
        if (outbound.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            if (outbound.TryGetProperty("oneOf", out var oneOf) &&
                oneOf.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                variants = oneOf;
            }
            else if (outbound.TryGetProperty("anyOf", out var anyOf) &&
                     anyOf.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                variants = anyOf;
            }
        }
        if (variants.ValueKind != System.Text.Json.JsonValueKind.Array) return (null, null);

        var order = new List<string>();
        var fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var variant in variants.EnumerateArray())
        {
            if (variant.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
            if (!variant.TryGetProperty("properties", out var props) ||
                props.ValueKind != System.Text.Json.JsonValueKind.Object) continue;

            var keys = new List<string>();
            foreach (var prop in props.EnumerateObject()) keys.Add(prop.Name);
            if (!keys.Contains("tag")) continue;

            if (!props.TryGetProperty("type", out var typeProp)) continue;
            var types = new List<string>();
            if (typeProp.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (typeProp.TryGetProperty("const", out var c) &&
                    c.ValueKind == System.Text.Json.JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(c.GetString()))
                {
                    types.Add(c.GetString()!);
                }
                else if (typeProp.TryGetProperty("enum", out var e) &&
                         e.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var item in e.EnumerateArray())
                        if (item.ValueKind == System.Text.Json.JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(item.GetString()))
                            types.Add(item.GetString()!);
                }
            }
            else if (typeProp.ValueKind == System.Text.Json.JsonValueKind.String &&
                     !string.IsNullOrWhiteSpace(typeProp.GetString()))
            {
                types.Add(typeProp.GetString()!);
            }

            foreach (var type in types)
            {
                if (order.Contains(type, StringComparer.OrdinalIgnoreCase)) continue; // первый вариант побеждает
                order.Add(type);
                fields[type] = keys;
            }
        }

        return order.Count > 0 ? (order, fields) : (null, null);
    }

    // ------------------------------------------------------------------ config
    public async Task<(bool Ok, string Message)> ValidateAsync(string configJson)
    {
        // Имя TUN-адаптера случайно на каждую сборку конфига — маскируем его, остальное сравниваем
        // как есть (порт Clash API обычно стабилен, см. GetClashPort). Тот же конфиг на том же ядре
        // проверять заново не нужно: результат sing-box check детерминирован.
        var norm = TunAdapterNameRegex().Replace(configJson, "\"interface_name\": \"VibeTun-#\"");
        if (norm == _checkedConfigNorm && Info.Path == _checkedCorePath && Info.Version == _checkedCoreVersion)
            return (true, "OK");
        var result = await RunCheckAsync(configJson, "config.check.json");
        if (result.Ok)
        {
            _checkedConfigNorm = norm;
            _checkedCorePath = Info.Path;
            _checkedCoreVersion = Info.Version;
        }
        return result;
    }

    /// <summary>
    /// Запуск <c>sing-box check</c> на отдельном временном файле. Ничего не стартует и прав не требует:
    /// эндпоинт WireGuard при проверке собирается в пользовательском стеке (gvisor), а не в системе.
    /// </summary>
    private async Task<(bool Ok, string Message)> RunCheckAsync(string configJson, string fileName = "config.probe.json",
        int timeoutMs = 20000)
    {
        if (!Info.Exists) return (false, L.T("S0311"));

        AppPaths.EnsureCreated();
        var probe = Path.Combine(AppPaths.RuntimeDir, fileName);
        try
        {
            await File.WriteAllTextAsync(probe, configJson, new UTF8Encoding(false));

            var psi = new ProcessStartInfo
            {
                FileName = Info.Path,
                Arguments = $"check -c \"{probe}\" -D \"{AppPaths.RuntimeDir}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, L.T("S0312"));

            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();

            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* ignore */ }
                // потоки вывода не ждём бесконечно: их может держать потомок ядра, который уже не выйдет
                try { await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(2000)); } catch { /* ignore */ }
                return (false, L.T("S0313"));
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (p.ExitCode == 0) return (true, "OK");

            var message = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr + "\n" + stdout;
            return (false, message.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            try { if (fileName != "config.check.json" && File.Exists(probe)) File.Delete(probe); } catch { /* ignore */ }
        }
    }

    // ------------------------------------------------------------------- start
    public async Task StartAsync(string configJson, int clashPort)
    {
        if (!Info.Exists) throw new InvalidOperationException(L.T("S0140"));

        // Гонка с удалением wintun-адаптера: при переключении режимов TUN остановка ядра удаляет
        // сетевой адаптер асинхронно (Windows завершает удаление ещё секунду-две), и мгновенный
        // повторный запуск падает: CreateAdapter видит ещё живой адаптер («Cannot create a file
        // when that file already exists»), OpenAdapter — уже удалённый («Element not found»), и
        // ядро выходит с FATAL «configure tun interface». Чуть позже удаление завершается, и
        // создание проходит — ровно то, что пользователь делает вручную («подождать и снова»).
        // На этот и подобные временные сбои повторяем запуск с паузой (имя TUN-адаптера каждый
        // раз новое — см. StartAttemptAsync).
        int[] retryDelaysMs = { 3000, 5000 };
        for (var attempt = 1; ; attempt++)
        {
            // lx-форк: сначала пробуем lxd-apply — смена конфига без убийства процесса
            // (проверка конфига в подпроцессе, затем Close→Start инстанса в том же процессе;
            // при сбое старта — автооткат на last-good). Любой сбой lxd-пути падает обратно
            // на обычный запуск ниже; если демон вообще не поднялся — дальше только он.
            if (Info.SupportsLxd && !_lxdBroken)
            {
                try
                {
                    await StartViaLxdAsync(configJson, clashPort);
                    return;
                }
                catch (Exception ex)
                {
                    AppendLog(L.F("S1032", FirstLine(ex.Message)));
                    try { await StopLxdSessionAsync(); } catch { /* ignore */ }
                }
            }

            await StartAttemptAsync(configJson, clashPort);
            if (State == ConnectionState.Running) return;
            if (attempt > retryDelaysMs.Length) return;

            var delayMs = retryDelaysMs[attempt - 1];
            AppendLog(L.T("S0314") +
                      L.F("S0315", delayMs / 1000, attempt + 1, retryDelaysMs.Length + 1));
            await Task.Delay(delayMs);
        }
    }

    /// <summary>Одна попытка запуска ядра: gRPC-режим с автоматическим откатом на run -c.</summary>
    private async Task StartAttemptAsync(string configJson, int clashPort)
    {
        await StopAsync();

        // Имя TUN-адаптера — новое на каждую попытку: адаптер предыдущего запуска может ещё
        // удаляться драйвером wintun, и его имя использовать нельзя (см. SingBoxConfigBuilder).
        configJson = RefreshTunAdapterName(configJson);

        AppPaths.EnsureCreated();

        // TUN-режим: снимаем остаточный wintun-адаптер прошлого сеанса (после Kill ядро
        // не успевает его удалить, и следующий старт падает с FATAL «adapter already exists»).
        if (TunCleanup.ConfigHasTun(configJson))
        {
            // PowerShell-очистка синхронная и может идти секунды — не держим ею UI-поток
            var cleanupError = await Task.Run(() => TunCleanup.PrepareForTun());
            if (cleanupError is not null)
                AppendLog(L.T("S0316") + cleanupError);
        }

        await File.WriteAllTextAsync(AppPaths.RuntimeConfig, configJson, new UTF8Encoding(false));
        _clashPort = clashPort;

        // Ядро из исходников nekobox умеет gRPC-режим — основной путь для VibeTun-сборки.
        // Любой сбой на этом пути (старый бинарник, порт, разбор конфига) — автоматический
        // откат на обычный запуск run -c, как раньше.
        if (Info.SupportsNekoRpc)
        {
            try
            {
                await StartViaRpcAsync(configJson);
                return;
            }
            catch (Exception ex)
            {
                AppendLog(L.T("S0317") + FirstLine(ex.Message) + L.T("S0318"));
                try { await StopAsync(); } catch { /* ignore */ }
            }
        }

        // gRPC-попытка могла успеть создать TUN-адаптер и упасть — его имя уже «горит»
        // (драйвер удаляет адаптер). Для запуска run -c берём свежее имя адаптера.
        configJson = RefreshTunAdapterName(configJson);
        await File.WriteAllTextAsync(AppPaths.RuntimeConfig, configJson, new UTF8Encoding(false));

        var psi = new ProcessStartInfo
        {
            FileName = Info.Path,
            Arguments = $"run -c \"{AppPaths.RuntimeConfig}\" -D \"{AppPaths.RuntimeDir}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        SetState(ConnectionState.Starting);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendLog(e.Data);
        process.ErrorDataReceived += (_, e) => AppendLog(e.Data);
        process.Exited += (_, _) =>
        {
            if (State != ConnectionState.Stopping)
            {
                AppendLog(L.F("S0319", SafeExitCode(process)));
                SetState(ConnectionState.Error);
            }
            else
            {
                SetState(ConnectionState.Stopped);
            }
        };

        lock (_sync) _process = process;

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var (up, apiUp) = await WaitForReadyAsync(process, configJson, clashPort);
        if (up)
        {
            SetState(ConnectionState.Running);
            AppendLog(apiUp ? L.T("S0320") : L.T("S0321"));
        }
        else
        {
            SetState(ConnectionState.Error);
        }
    }

    /// <summary>
    /// Запуск/переключение через lxd-демон lx-форка: POST /admin/apply меняет конфиг без
    /// перезапуска процесса ядра — демон проверяет конфиг в подпроцессе (ошибка → ничего не
    /// тронуто), затем Close→Start инстанса в том же процессе; при сбое старта сам откатывается
    /// на last-good. Демон живёт между сеансами, поэтому переключение профиля — это один
    /// HTTP-запрос вместо kill + respawn с паузами 3/5 с и гонками wintun.
    /// </summary>
    private async Task StartViaLxdAsync(string configJson, int clashPort)
    {
        // Порядок с фоновой остановкой (StopProxyAsync гасит ядро в фоне): пока её StopAsync
        // держит _stopGate, старт ждёт здесь — иначе apply ушёл бы раньше /admin/stop, и демон
        // остановил бы только что поднятый инстанс (лог «switched» → сразу «stopped»).
        await _stopGate.WaitAsync();
        try
        {
            await StartViaLxdCoreAsync(configJson, clashPort);
        }
        finally
        {
            _stopGate.Release();
        }
    }

    private async Task StartViaLxdCoreAsync(string configJson, int clashPort)
    {
        // Предыдущий сеанс мог идти обычным путём (run -c / nekobox) — он держит clash-порт.
        // Гейт уже наш, поэтому StopAsync не зовём (рекурсивно ждал бы гейт) — гасим напрямую.
        bool legacyRunning;
        lock (_sync) legacyRunning = _process is not null || _rpc is not null;
        if (legacyRunning)
        {
            try { await StopCoreAsync(); }
            catch (Exception ex)
            {
                AppendLog(L.T("S0327") + FirstLine(ex.Message));
                SetState(ConnectionState.Stopped);
            }
        }

        SetState(ConnectionState.Starting);
        AppPaths.EnsureCreated();

        // Свежее имя адаптера на каждый старт — гонка с удалением старого у драйвера wintun.
        configJson = RefreshTunAdapterName(configJson);

        await EnsureLxdAsync();

        // Остатки прошлого сеанса: пока инстанс в демоне жив, его адаптер снимет сам swap
        // (Close), а фантомы Device Manager чистит запуск приложения — полная очистка нужна
        // только когда демон простаивает или инстанс упал: старый видимый адаптер мог
        // остаться после Kill. На живом инстансе чистка лишь замедляла бы переключение.
        if (TunCleanup.ConfigHasTun(configJson) && !await LxdIsStartedAsync())
        {
            // PowerShell-очистка синхронная и может идти секунды — не держим ею UI-поток
            var cleanupError = await Task.Run(() => TunCleanup.PrepareForTun());
            if (cleanupError is not null)
                AppendLog(L.T("S0316") + cleanupError);
        }

        // Логи инстанса: в lxd stdout перехватывает демон, а не мы — пишем их в core.log
        // на уровне конфига и читаем файл в кольцо (иначе пропадают строки подключений).
        // Ротация — только на неживом инстансе: живой держит файл открытым и продолжил бы
        // писать уже в core.log.old (дескриптор следует за переименованием).
        if (!await LxdIsStartedAsync()) RotateCoreLogIfNeeded();
        var logOffset = CoreLogLength();
        configJson = WithLxdLogOutput(configJson);

        await File.WriteAllTextAsync(AppPaths.RuntimeConfig, configJson, new UTF8Encoding(false));
        _clashPort = clashPort;

        AppendLog(L.T("S1030"));
        var applyError = await LxdApplyAsync(configJson);
        if (applyError is not null) throw new InvalidOperationException(applyError);
        lock (_sync) _lxdSession = true;
        StartLxdLogTail(logOffset);

        // Apply отвечает 200 только после успешного старта инстанса; ждём clash API и
        // появления wintun-адаптера (сигнал готовности TUN — как в WaitForReadyAsync).
        var wantTun = TunCleanup.ConfigHasTun(configJson);
        var tunName = TunAdapterNameRegex().Match(configJson).Groups["name"].Value;
        using var api = new ClashApiClient();
        var apiUp = false;
        var deadline = DateTime.UtcNow.AddSeconds(wantTun ? 15 : 6);
        while (DateTime.UtcNow < deadline)
        {
            if (!apiUp && await api.PingAsync(clashPort)) apiUp = true;
            var tunReady = !wantTun || TunAdapterExists(tunName);
            if (apiUp && tunReady)
            {
                await Task.Delay(wantTun ? 1000 : 300);
                SetState(ConnectionState.Running);
                AppendLog(L.T("S1031"));
                return;
            }
            await Task.Delay(250);
        }
        throw new InvalidOperationException(L.T("S1033"));
    }

    /// <summary>
    /// Держит lxd-демон: усыновляет живой (сирота после падения приложения — port.txt и
    /// daemon.json переживают его) либо поднимает новый. Адрес демон читает только из
    /// <c>&lt;state-dir&gt;/daemon.json</c> — файл пишем сами.
    /// </summary>
    private async Task EnsureLxdAsync()
    {
        if (_lxd is { HasExited: false } && _lxdPort > 0 && await LxdStatusOkAsync(_lxdPort)) return;

        var stateDir = Path.Combine(AppPaths.RuntimeDir, "lxd");
        try { Directory.CreateDirectory(stateDir); } catch { /* ignore */ }

        var portFile = Path.Combine(stateDir, "port.txt");
        var savedPort = 0;
        try
        {
            if (File.Exists(portFile))
                int.TryParse(File.ReadAllText(portFile).Trim(), out savedPort);
        }
        catch { /* ignore */ }

        Exception? lastError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var port = attempt == 0 && savedPort > 0 ? savedPort : FreePort.Get();

            // Живой демон в НАШЕМ state-dir — переиспользуем (следующий старт пойдёт через apply).
            if (await LxdMatchesStateAsync(port, stateDir))
            {
                _lxdPort = port;
                AppendLog(L.F("S1029", port));
                return;
            }

            try
            {
                await SpawnLxdAsync(port, stateDir, portFile);
                _lxdPort = port;
                AppendLog(L.F("S1015", port));
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;   // демон сам убит внутри SpawnLxdAsync; порт чужой — не трогаем
            }
        }

        _lxdBroken = true;
        throw new InvalidOperationException(FirstLine(lastError?.Message ?? "lxd"));
    }

    /// <summary>Поднимает демон и ждёт, пока admin-порт начнёт отвечать.</summary>
    private async Task SpawnLxdAsync(int port, string stateDir, string portFile)
    {
        var daemonJson = Path.Combine(stateDir, "daemon.json");
        File.WriteAllText(daemonJson, JsonSerializer.Serialize(new { listen = $"127.0.0.1:{port}" }));
        try { File.WriteAllText(portFile, port.ToString()); } catch { /* ignore */ }

        var psi = new ProcessStartInfo
        {
            FileName = Info.Path,
            Arguments = $"lxd --state-dir \"{stateDir}\"",
            WorkingDirectory = AppPaths.RuntimeDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendLog(e.Data);
        process.ErrorDataReceived += (_, e) => AppendLog(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                var code = SafeExitCode(process);
                process.Dispose();
                throw new InvalidOperationException($"lxd exited with code {code}");
            }
            if (await LxdStatusOkAsync(port))
            {
                lock (_sync) _lxd = process;
                return;
            }
            await Task.Delay(250);
        }

        try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
        process.Dispose();
        throw new InvalidOperationException("lxd: timeout waiting for admin port");
    }

    private static string LxdBase(int port) => $"http://127.0.0.1:{port}";

    private async Task<bool> LxdStatusOkAsync(int port)
    {
        try
        {
            using var resp = await LxdProbeHttp.GetAsync($"{LxdBase(port)}/admin/status");
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Живёт ли на порту демон ИМЕННО в нашем state-dir (чужой lx-демон не усыновляем).</summary>
    private async Task<bool> LxdMatchesStateAsync(int port, string stateDir)
    {
        try
        {
            using var resp = await LxdProbeHttp.GetAsync($"{LxdBase(port)}/admin/info");
            if (!resp.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var reported = doc.RootElement.TryGetProperty("state_dir", out var value)
                ? value.GetString() ?? ""
                : "";
            if (reported.Length == 0) return false;
            static string Norm(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');
            return string.Equals(Norm(reported), Norm(stateDir), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <returns>null — конфиг применён; иначе текст ошибки демона (422 — конфиг отвергнут, ядро не тронуто).</returns>
    private async Task<string?> LxdApplyAsync(string configJson)
    {
        using var content = new StringContent(configJson, Encoding.UTF8, "application/json");
        using var resp = await LxdHttp.PostAsync($"{LxdBase(_lxdPort)}/admin/apply", content);
        if (resp.IsSuccessStatusCode) return null;
        return FirstLxdError(await resp.Content.ReadAsStringAsync());
    }

    private static string FirstLxdError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var value))
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text)) return text!;
            }
        }
        catch { /* не JSON — отдаём как есть */ }
        return string.IsNullOrWhiteSpace(body) ? "unknown error" : body;
    }

    /// <summary>Инстанс в демоне сейчас запущен? (выбор объёма очистки адаптеров перед apply)</summary>
    private async Task<bool> LxdIsStartedAsync()
    {
        if (_lxdPort <= 0) return false;
        try
        {
            using var resp = await LxdProbeHttp.GetAsync($"{LxdBase(_lxdPort)}/admin/status");
            if (!resp.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("status", out var value) &&
                   string.Equals(value.GetString(), "started", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    /// <summary>Остановить инстанс в демоне; сам демон остаётся жить — следующий старт идёт через apply.</summary>
    private async Task StopLxdSessionAsync()
    {
        lock (_sync) _lxdSession = false;
        StopLxdLogTail();
        if (_lxdPort <= 0) return;
        try
        {
            using var content = new StringContent("", Encoding.UTF8, "application/json");
            using var resp = await LxdHttp.PostAsync($"{LxdBase(_lxdPort)}/admin/stop", content);
        }
        catch { /* демон мог умереть — останавливать нечего */ }
    }

    /// <summary>Текущая длина core.log: стартовый отсчёт хвоста, чтобы не читать старое содержимое.</summary>
    private const long CoreLogMaxBytes = 20L * 1024 * 1024;

    /// <summary>В lxd-режиме core.log пишет само ядро и растёт без ограничений (демон живёт неделями):
    /// при старте инстанса файл больше 20 МБ уходит в core.log.old (прежний .old затирается).
    /// Хвост StartLxdLogTail пересоздание файла обрабатывает сам («файл пересоздан — с нуля»).</summary>
    private static void RotateCoreLogIfNeeded()
    {
        try
        {
            var path = Path.Combine(AppPaths.LogsDir, "core.log");
            if (!File.Exists(path) || new FileInfo(path).Length <= CoreLogMaxBytes) return;
            File.Move(path, path + ".old", true);
        }
        catch { /* файл занят или нет прав — попробуем при следующем старте */ }
    }

    private static long CoreLogLength()
    {
        try
        {
            var path = Path.Combine(AppPaths.LogsDir, "core.log");
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// Для lxd: stdout инстанса перехватывает демон (мы его не видим) — включаем логам файл
    /// на уровне конфига; <see cref="StartLxdLogTail"/> подхватит его в кольцо приложения.
    /// </summary>
    private static string WithLxdLogOutput(string configJson)
    {
        try
        {
            if (JsonNode.Parse(configJson) is not JsonObject root) return configJson;
            if (root["log"] is not JsonObject log)
            {
                log = new JsonObject();
                root["log"] = log;
            }
            log["output"] = Path.Combine(AppPaths.LogsDir, "core.log");
            return root.ToJsonString();
        }
        catch { return configJson; }
    }

    /// <summary>
    /// Читает новые строки core.log в кольцо приложения, пока живёт lxd-сеанс (формат и
    /// попадание в app.log — те же, что у перехвата stdout в обычных режимах).
    /// </summary>
    private void StartLxdLogTail(long offset)
    {
        StopLxdLogTail();
        var cts = new CancellationTokenSource();
        _lxdLogTail = cts;
        var path = Path.Combine(AppPaths.LogsDir, "core.log");
        _ = Task.Run(async () =>
        {
            FileStream? stream = null;
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[8192];
            var chars = new char[8192];
            var pending = new StringBuilder();
            try
            {
                // инстанс может создать файл не мгновенно
                while (!File.Exists(path) && !cts.IsCancellationRequested)
                    await Task.Delay(300, cts.Token);

                stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < offset) { stream.Position = 0; decoder.Reset(); }   // файл пересоздан
                else stream.Position = offset;

                while (!cts.IsCancellationRequested)
                {
                    if (stream.Length < stream.Position)   // пересоздан под нами — начинаем заново
                    {
                        stream.Position = 0;
                        decoder.Reset();
                        pending.Clear();
                    }
                    if (stream.Length > stream.Position)
                    {
                        var read = await stream.ReadAsync(bytes.AsMemory(), cts.Token);
                        if (read > 0)
                        {
                            var count = decoder.GetChars(bytes, 0, read, chars, 0);
                            pending.Append(chars, 0, count);
                            var text = pending.ToString();
                            var cut = text.LastIndexOf('\n');
                            if (cut >= 0)
                            {
                                pending.Clear();
                                pending.Append(text, cut + 1, text.Length - cut - 1);
                                foreach (var raw in text[..cut].Split('\n'))
                                {
                                    var line = raw.TrimEnd('\r');
                                    if (line.Length > 0) AppendLog(line);
                                }
                            }
                        }
                    }
                    await Task.Delay(300, cts.Token);
                }
            }
            catch (OperationCanceledException) { /* сеанс закончился */ }
            catch { /* файл могли закрыть/пересоздать — хвост перезапустится со следующим apply */ }
            finally { stream?.Dispose(); }
        });
    }

    private void StopLxdLogTail()
    {
        try
        {
            _lxdLogTail?.Cancel();
            _lxdLogTail?.Dispose();
        }
        catch { /* ignore */ }
        _lxdLogTail = null;
    }

    /// <summary>
    /// Выход из приложения: остановить инстанс и убить lxd-демон, чтобы не остался сиротой.
    /// Обычное отключение (StopAsync) демона НЕ трогает — ради этого всё и затевается.
    /// </summary>
    public async Task ShutdownLxdAsync()
    {
        int port;
        Process? daemon;
        lock (_sync)
        {
            port = _lxdPort;
            daemon = _lxd;
            _lxd = null;
            _lxdPort = 0;
            _lxdSession = false;
        }
        StopLxdLogTail();
        if (port <= 0 && daemon is null) return;

        if (port > 0)
        {
            // /admin/stop аккуратно закрывает инстанс — драйвер успевает удалить wintun-адаптер
            try
            {
                using var content = new StringContent("", Encoding.UTF8, "application/json");
                using var resp = await LxdHttp.PostAsync($"{LxdBase(port)}/admin/stop", content);
            }
            catch { /* ignore */ }
        }

        if (daemon is { HasExited: false })
        {
            try { daemon.Kill(entireProcessTree: true); } catch { /* ignore */ }
            try { daemon.WaitForExit(2000); } catch { /* ignore */ }
            return;
        }

        // Демон усыновлён (не наш потомок) — убиваем, только если это точно он в нашем state-dir
        if (port > 0)
        {
            var stateDir = Path.Combine(AppPaths.RuntimeDir, "lxd");
            if (await LxdMatchesStateAsync(port, stateDir))
                await KillLxdByPortAsync(port);
        }
    }

    /// <summary>Убить процесс, слушающий lxd-порт (вызывать только после подтверждения state-dir).</summary>
    private static async Task KillLxdByPortAsync(int port)
    {
        if (port <= 0) return;
        await Task.Run(() =>
        {
            try
            {
                var script =
                    "$c = Get-NetTCPConnection -LocalPort " + port +
                    " -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1; " +
                    "if ($null -ne $c) { Stop-Process -Id $c.OwningProcess -Force -ErrorAction SilentlyContinue }";
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell",
                    Arguments = "-NoProfile -NonInteractive -Command \"" + script + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p is null) return;
                if (!p.WaitForExit(5000))
                {
                    try { p.Kill(); } catch { /* ignore */ }
                }
            }
            catch { /* ignore */ }
        });
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch { return -1; }
    }

    /// <summary>
    /// Ждёт готовности ядра и возвращает (ядро живо и готово, отвечает ли clash API).
    /// Ключевой момент: TUN-адаптер стартует дольше всех (его создание может ждать завершения
    /// удаления адаптера предыдущего запуска — до ~15 с), при этом clash API уже отвечает.
    /// Если считать ядро запущенным по одному API, получаем ложное «Подключено» с последующим
    /// FATAL («Ошибка ядра» уже после подключения) и без автоповтора. Поэтому при TUN-конфиге
    /// успех фиксируется только когда адаптер реально появился в системе; выход процесса
    /// в любой момент — это ошибка попытки (её подхватит повтор в StartAsync).
    /// </summary>
    private async Task<(bool Up, bool ApiUp)> WaitForReadyAsync(Process process, string configJson, int clashPort)
    {
        var tunName = TunAdapterNameRegex().Match(configJson).Groups["name"].Value;
        var wantTun = tunName.Length > 0 || configJson.Contains("tun-in", StringComparison.Ordinal);

        using var api = new ClashApiClient();
        var apiUp = false;
        // TUN ждать дольше: создание адаптера упирается в драйвер wintun
        var deadline = DateTime.UtcNow.AddSeconds(wantTun ? 25 : 6);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                // даём stderr/stdout доехать из асинхронных обработчиков, чтобы FATAL попал в лог
                await Task.Delay(400);
                return (false, apiUp);
            }
            if (!apiUp && await api.PingAsync(clashPort)) apiUp = true;
            var tunReady = !wantTun || TunAdapterExists(tunName) || TunStartLogged();
            if (apiUp && tunReady)
            {
                // короткая выдержка: ошибки настройки адаптера (IP, стек) сыпятся сразу после создания.
                // Без TUN адаптера нет — ждать нечего, оставляем паузу на случай мгновенного FATAL.
                await Task.Delay(wantTun ? 1500 : 400);
                return (!process.HasExited, apiUp);
            }
            await Task.Delay(250);
        }

        return (!process.HasExited, apiUp);
    }

    /// <summary>Ядро сообщило, что TUN-inbound реально поднят
    /// («inbound/tun[tun-in]: started at …») — надёжный сигнал готовности TUN.</summary>
    private bool TunStartLogged()
    {
        lock (_sync)
        {
            return _recentLog.TakeLast(80).Any(l =>
                l.Contains("started at ", StringComparison.Ordinal) &&
                l.Contains("tun[", StringComparison.Ordinal));
        }
    }

    /// <summary>Появился ли в системе сетевой интерфейс с таким именем (wintun-адаптер создан).</summary>
    private static bool TunAdapterExists(string adapterName)
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                if (string.Equals(nic.Name, adapterName, StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        catch { /* ignore */ }
        return false;
    }

    /// <summary>
    /// Запуск через gRPC-режим nekobox_core: процесс <c>sing-box nekobox --token … --port …</c>
    /// слушает 127.0.0.1, конфиг уходит по RPC Start (та же семантика, что у run -c: разбор,
    /// instance.Start(), clash API поднимается внутри инстанса). Логи ядра идут в neko.log
    /// в RuntimeDir (рабочая директория процесса) и дублируются в кольцо приложения.
    /// </summary>
    private async Task StartViaRpcAsync(string configJson)
    {
        var token = Guid.NewGuid().ToString("N");
        var port = FreePort.Get();

        var psi = new ProcessStartInfo
        {
            FileName = Info.Path,
            Arguments = $"nekobox --token {token} --port {port}",
            WorkingDirectory = AppPaths.RuntimeDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        SetState(ConnectionState.Starting);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendLog(e.Data);
        process.ErrorDataReceived += (_, e) => AppendLog(e.Data);
        process.Exited += (_, _) =>
        {
            if (State != ConnectionState.Stopping)
            {
                AppendLog(L.F("S0319", SafeExitCode(process)));
                SetState(ConnectionState.Error);
            }
            else
            {
                SetState(ConnectionState.Stopped);
            }
        };

        lock (_sync) _process = process;

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // ждём, пока gRPC-порт откроется (RunCore: SetupLog → Listen), до 5 секунд
        var listening = false;
        for (var i = 0; i < 50; i++)
        {
            if (process.HasExited) break;
            if (IsPortListening(port))
            {
                listening = true;
                break;
            }
            await Task.Delay(100);
        }

        if (!listening)
            throw new InvalidOperationException(process.HasExited
                ? L.F("S0322", SafeExitCode(process))
                : L.T("S0323"));

        var rpc = new NekoCoreRpcClient($"http://127.0.0.1:{port}", token);
        string? rpcError;
        try
        {
            rpcError = await rpc.StartAsync(configJson, new[] { "proxy" });
        }
        catch
        {
            rpc.Dispose();
            throw;
        }

        if (!string.IsNullOrEmpty(rpcError))
        {
            rpc.Dispose();
            throw new InvalidOperationException(L.T("S0324") + rpcError);
        }

        lock (_sync) _rpc = rpc;

        // clash API живёт внутри инстанса — та же проверка готовности, что и в run -c
        var (up, apiUp) = await WaitForReadyAsync(process, configJson, _clashPort);
        if (up)
        {
            SetState(ConnectionState.Running);
            AppendLog(apiUp
                ? L.T("S0325")
                : L.T("S0326"));
        }
        else
        {
            SetState(ConnectionState.Error);
        }
    }

    private static bool IsPortListening(int port)
    {
        try
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Остановка ядра. Сначала мягкая команда по gRPC (не дольше 3 с), затем Ctrl+C (не дольше 2 с)
    /// и Kill. Все ожидания ограничены по времени: остановка не может зависнуть навсегда.
    /// Параллельные вызовы выстраиваются в очередь: второй дождётся завершения первого.
    /// </summary>
    public async Task StopAsync()
    {
        await _stopGate.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        catch (Exception ex)
        {
            AppendLog(L.T("S0327") + FirstLine(ex.Message));
            SetState(ConnectionState.Stopped);   // состояние всё равно должно стать «Отключено»
        }
        finally
        {
            _stopGate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        StopLxdLogTail();
        Process? process;
        NekoCoreRpcClient? rpc;
        bool lxdSession;
        lock (_sync)
        {
            process = _process;
            rpc = _rpc;
            _rpc = null;
            lxdSession = _lxdSession;
            _lxdSession = false;
        }
        if (process is null && rpc is null && !lxdSession) return;

        SetState(ConnectionState.Stopping);

        // Сеанс через lxd: просим демон остановить инстанс (закрывает сокеты/туннели и
        // удаляет wintun-адаптер). Сам демон остаётся жить — следующий старт пойдёт через
        // apply без respawn процесса. Ошибка остановки не шумит: демон мог уже умереть,
        // а S0328 «Ядро остановлено» всё равно уйдёт.
        if (lxdSession)
        {
            try
            {
                using var content = new StringContent("", Encoding.UTF8, "application/json");
                using var resp = await LxdHttp.PostAsync($"{LxdBase(_lxdPort)}/admin/stop", content);
                if (resp.IsSuccessStatusCode) AppendLog(L.T("S1034"));
            }
            catch { /* ignore */ }
        }

        // Сначала просим инстанс остановиться аккуратно (закрывает сокеты/туннели),
        // затем убиваем процесс-хост целиком — как и в обычном режиме.
        if (rpc is not null)
        {
            try { await rpc.StopAsync(); } catch { /* ignore */ }
            rpc.Dispose();
        }

        if (process is not null)
        {
            await KillProcessAsync(process, TimeSpan.FromSeconds(2));
            lock (_sync)
            {
                if (ReferenceEquals(_process, process)) _process = null;
            }
        }

        AppendLog(L.T("S0328"));
        SetState(ConnectionState.Stopped);
    }

    /// <summary>
    /// Завершает процесс ядра и ждёт его выхода не дольше <paramref name="timeout"/>.
    /// Process.WaitForExitAsync здесь не используем: он дополнительно ждёт закрытия потоков stdout/stderr
    /// без таймаута, а их может держать живой потомок ядра, и тогда ожидание не заканчивается.
    /// Событие Exited подписываем до проверки HasExited, чтобы не пропустить выход процесса.
    /// </summary>
    /// <summary>
    /// Мягкая остановка sing-box через Ctrl+C: ядро успевает снять маршруты и удалить
    /// wintun-адаптер само. Без этого после Kill адаптер остаётся, и следующий старт
    /// падает с «create adapter: file already exists».
    /// </summary>
    private static async Task<bool> TryGracefulShutdownAsync(Process process, TimeSpan timeout)
    {
        try
        {
            FreeConsole();
            if (!AttachConsole((uint)process.Id)) return false;
            try
            {
                // игнорируем Ctrl+C в своей консоли, пока шлём его ядру
                SetConsoleCtrlHandler(null, true);
                if (!GenerateConsoleCtrlEvent(CtrlCEvent, 0)) return false;
                var wait = process.WaitForExitAsync();
                return await Task.WhenAny(wait, Task.Delay(timeout)) == wait;
            }
            finally
            {
                FreeConsole();
            }
        }
        catch
        {
            return false;
        }
    }

    private delegate bool ConsoleCtrlHandlerRoutine(uint ctrlType);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool FreeConsole();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool AttachConsole(uint dwProcessId);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandlerRoutine? handler, bool add);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);
    private const uint CtrlCEvent = 0;

    private async Task KillProcessAsync(Process process, TimeSpan timeout)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler onExited = (_, _) => exited.TrySetResult();
        try
        {
            process.Exited += onExited;   // EnableRaisingEvents включён при создании процесса
            if (!process.HasExited)
            {
                // Сначала мягкая остановка (Ctrl+C), по таймауту — Kill. 2 с хватает типичному
                // завершению (включая удаление wintun-адаптера драйвером); зависший процесс
                // убиваем — остаточный адаптер снимет PrepareForTun, имя берётся новое.
                if (!await TryGracefulShutdownAsync(process, TimeSpan.FromSeconds(2)))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex)
                    {
                        AppendLog(L.T("S0329") + FirstLine(ex.Message));
                    }

                    if (!process.HasExited)
                        await Task.WhenAny(exited.Task, Task.Delay(timeout));
                }
            }

            if (!process.HasExited)
                AppendLog(L.T("S0330") + (int)timeout.TotalSeconds + L.T("S0331"));
        }
        catch (Exception ex)
        {
            AppendLog(L.T("S0332") + FirstLine(ex.Message));
        }
        finally
        {
            process.Exited -= onExited;
            try { process.CancelOutputRead(); } catch { /* поток вывода уже остановлен */ }
            try { process.CancelErrorRead(); } catch { /* поток ошибок уже остановлен */ }
            try { process.Dispose(); } catch { /* ignore */ }
        }
    }

    public async Task<int> MeasureDelayAsync(string proxyTag = "proxy", int timeoutMs = 6000,
        CancellationToken ct = default)
    {
        if (State != ConnectionState.Running || _clashPort == 0) return -1;
        using var api = new ClashApiClient();
        return await api.MeasureDelayAsync(_clashPort, proxyTag, timeoutMs, ct);
    }

    /// <summary>
    /// Подменяет имя TUN-адаптера в конфиге на свежее (случайный суффикс). Каждый запуск ядра
    /// должен получать новое имя: старый адаптер после остановки/падения ядра удаляется драйвером
    /// wintun асинхронно, и повторное использование имени даёт FATAL «configure tun interface:
    /// (create adapter: … already exists | open existing adapter: Element not found)».
    /// </summary>
    private static string RefreshTunAdapterName(string configJson)
    {
        var name = "\"interface_name\":\"VibeTun-" + Guid.NewGuid().ToString("N")[..8] + "\"";
        var m = TunAdapterNameRegex().Match(configJson);
        if (m.Success)
            return string.Concat(configJson.AsSpan(0, m.Index), name, configJson.AsSpan(m.Index + m.Length));
        // Поля нет (конфиг собран старой версией билдера) — вписываем его в TUN-inbound по тегу.
        var tag = TunTagRegex().Match(configJson);
        if (tag.Success)
            return string.Concat(configJson.AsSpan(0, tag.Index + tag.Length), ",", name, configJson.AsSpan(tag.Index + tag.Length));
        return configJson;
    }

    [GeneratedRegex("\"tag\"\\s*:\\s*\"tun-in\"")]
    private static partial Regex TunTagRegex();

    private void SetState(ConnectionState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    private void AppendLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        // Short form for diagnostics only; LogReceived preserves the original file entry.
        var shortLine = LogFormat.Shorten(line);
        lock (_sync)
        {
            _recentLog.Add(shortLine);
            if (_recentLog.Count > 500) _recentLog.RemoveRange(0, 200);
        }
        LogReceived?.Invoke(line);   // preserve the full original entry in the file log
    }

    public string RecentLogText()
    {
        lock (_sync) return string.Join(Environment.NewLine, _recentLog.TakeLast(25));
    }

    public void Dispose()
    {
        try
        {
            _rpc?.Dispose();
        }
        catch { /* ignore */ }
        try
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
        // Сирота-страховка (exit watchdog): обычный выход убивает демон через ShutdownLxdAsync,
        // здесь — на случай если тот путь не прошёл.
        StopLxdLogTail();
        try
        {
            if (_lxd is { HasExited: false }) _lxd.Kill(entireProcessTree: true);
        }
        catch { /* ignore */ }
    }
}
