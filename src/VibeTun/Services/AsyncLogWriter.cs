using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace VibeTun.Services;

/// <summary>
/// Фоновая запись app.log. Раньше каждая строка лога открывала файл заново (File.AppendAllText +
/// FileInfo.Length под lock) прямо в потоке чтения stdout ядра: при всплеске логов на коннекте
/// дисковая запись тормозила чтение, пайп stdout ядра (64 КБ) заполнялся — и само ядро вставало
/// на записи лога. Теперь горячий путь — только Enqueue в очередь; один фоновый писатель раз в
/// 300 мс забирает всю пачку и пишет её одним открытием файла. Лимит размера проверяется на пачку.
/// </summary>
public sealed class AsyncLogWriter
{
    private readonly string _path;
    private readonly long _limitBytes;
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;

    public AsyncLogWriter(string path, long limitBytes)
    {
        _path = path;
        _limitBytes = limitBytes;
        _worker = Task.Run(RunAsync);
    }

    /// <summary>Строка с меткой времени — форматируем сразу, чтобы сохранить время события,
    /// а не время записи пачки. Дёшево: ни диска, ни lock.</summary>
    public void Enqueue(string line) =>
        _queue.Enqueue($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}{Environment.NewLine}");

    private async Task RunAsync()
    {
        while (true)
        {
            try { await Task.Delay(300, _cts.Token); }
            catch (OperationCanceledException) { break; }
            Flush();
        }
        Flush();   // остаток очереди при остановке
    }

    /// <summary>Синхронно дописывает накопленное; вызывается писателем и при завершении приложения.</summary>
    public void Flush()
    {
        if (_queue.IsEmpty) return;
        try
        {
            var batch = new StringBuilder();
            while (_queue.TryDequeue(out var line)) batch.Append(line);
            if (batch.Length == 0) return;

            // журнал на диске ограничен: без этого фон из повторов забивал место и тормозил записью
            if (File.Exists(_path) && new FileInfo(_path).Length > _limitBytes) File.Delete(_path);
            File.AppendAllText(_path, batch.ToString());
        }
        catch { /* лог не должен ронять приложение */ }
    }

    /// <summary>Останавливает писателя, дождавшись записи остатка (последние строки важны при сбоях).</summary>
    public void Shutdown()
    {
        _cts.Cancel();
        try { _worker.Wait(1500); } catch { /* ignore */ }
        _cts.Dispose();
    }
}
