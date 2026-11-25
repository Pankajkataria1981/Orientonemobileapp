using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orient.Infrastructure.Logging;

public sealed class FileLoggingOptions
{
    public const string Section = "Logging:File";
    /// <summary>Folder for log files; empty disables file logging. Example: C:\OrientData\Logs\Api</summary>
    public string? Path { get; set; }
    public string FilePrefix { get; set; } = "orient";
    public long MaxFileBytes { get; set; } = 50L * 1024 * 1024;
    public int RetainedFiles { get; set; } = 31;
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;
}

/// <summary>
/// Minimal structured (JSON lines) rolling file logger: one file per day (+ numeric suffix when MaxFileBytes is exceeded), oldest files deleted
/// beyond RetainedFiles. Writes on a background thread through a bounded channel so request threads never block on disk I/O.
/// Chosen over Serilog to avoid an extra dependency for a single sink; console logging uses the built-in JSON console formatter.
/// </summary>
[ProviderAlias("File")]
public sealed class RollingFileLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly FileLoggingOptions _o;
    private readonly Channel<string> _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task _writer;
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private IExternalScopeProvider? _scopes;

    public RollingFileLoggerProvider(IOptions<FileLoggingOptions> options)
    {
        _o = options.Value;
        _writer = string.IsNullOrWhiteSpace(_o.Path) ? Task.CompletedTask : Task.Run(WriteLoopAsync);
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(_o.Path);

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    private async Task WriteLoopAsync()
    {
        Directory.CreateDirectory(_o.Path!);
        StreamWriter? writer = null;
        string? currentFile = null;
        try
        {
            await foreach (var line in _channel.Reader.ReadAllAsync())
            {
                try
                {
                    var target = TargetFile();
                    if (target != currentFile)
                    {
                        writer?.Dispose();
                        writer = new StreamWriter(new FileStream(target, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = false };
                        currentFile = target;
                        Prune();
                    }
                    await writer!.WriteLineAsync(line);
                    if (_channel.Reader.Count == 0) await writer.FlushAsync();
                }
                catch (IOException) { writer?.Dispose(); writer = null; currentFile = null; }
            }
        }
        finally { writer?.Dispose(); }
    }

    private string TargetFile()
    {
        var day = DateTime.UtcNow.ToString("yyyyMMdd");
        for (var i = 0; ; i++)
        {
            var f = System.IO.Path.Combine(_o.Path!, $"{_o.FilePrefix}-{day}{(i == 0 ? "" : "-" + i)}.log");
            if (!File.Exists(f) || new FileInfo(f).Length < _o.MaxFileBytes) return f;
        }
    }

    private void Prune()
    {
        try
        {
            foreach (var old in new DirectoryInfo(_o.Path!).GetFiles(_o.FilePrefix + "-*.log").OrderByDescending(f => f.LastWriteTimeUtc).Skip(Math.Max(1, _o.RetainedFiles)))
                old.Delete();
        }
        catch (IOException) { /* best effort */ }
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        try { _writer.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
    }

    private sealed class FileLogger(RollingFileLoggerProvider p, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => p._scopes?.Push(state);
        public bool IsEnabled(LogLevel logLevel) => p.Enabled && logLevel >= p._o.MinimumLevel && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var entry = new Dictionary<string, object?>
            {
                ["ts"] = DateTime.UtcNow.ToString("O"), ["level"] = logLevel.ToString(), ["category"] = category, ["eventId"] = eventId.Id == 0 ? null : eventId.Id,
                ["message"] = formatter(state, exception)
            };
            if (state is IEnumerable<KeyValuePair<string, object?>> props)
                foreach (var kv in props.Where(kv => kv.Key != "{OriginalFormat}")) entry["p_" + kv.Key] = kv.Value?.ToString();
            var scopes = new List<string>();
            p._scopes?.ForEachScope((s, list) =>
            {
                if (s is IEnumerable<KeyValuePair<string, object?>> kvs) foreach (var kv in kvs) entry["s_" + kv.Key] = kv.Value?.ToString();
                else if (s is not null) list.Add(s.ToString()!);
            }, scopes);
            if (scopes.Count > 0) entry["scopes"] = scopes;
            if (exception is not null) entry["exception"] = exception.ToString();
            p._channel.Writer.TryWrite(JsonSerializer.Serialize(entry));
        }
    }
}

public static class FileLoggingExtensions
{
    public static ILoggingBuilder AddOrientFileLogging(this ILoggingBuilder builder, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        builder.Services.Configure<FileLoggingOptions>(configuration.GetSection(FileLoggingOptions.Section));
        builder.Services.AddSingleton<ILoggerProvider, RollingFileLoggerProvider>();
        return builder;
    }
}
