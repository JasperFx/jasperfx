using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// One entry <see cref="ComplianceLogCapture" /> took in: the logger's category, the level, the formatted message and
/// the exception logged with it, if any.
/// </summary>
public sealed record ComplianceLogEntry(string Category, LogLevel Level, string Message, Exception? Exception);

/// <summary>
/// jasperfx#1493: a logging provider that keeps every entry it is handed, at every level, for the daemon logging facts of
/// <see cref="ProjectionCoordinatorCompliance{TFixture,TOperations,TQuerySession}" />. The suite hands one to the
/// coordinator host through <see cref="ComplianceCoordinatorHostOptions.LoggerProvider" />, and the fixture adds it to
/// the host's logging the way an application adds its own provider.
/// </summary>
/// <remarks>
/// Thread-safe: the daemon logs from its own threads while a fact reads <see cref="Entries" />.
/// </remarks>
public sealed class ComplianceLogCapture : ILoggerProvider
{
    private readonly List<ComplianceLogEntry> _entries = new();

    /// <summary>A copy of everything logged so far, oldest first.</summary>
    public IReadOnlyList<ComplianceLogEntry> Entries
    {
        get
        {
            lock (_entries)
            {
                return _entries.ToArray();
            }
        }
    }

    /// <summary>Everything logged so far, one line an entry, for a failure message.</summary>
    public string Dump()
        => string.Join(System.Environment.NewLine,
            Entries.Select(x => $"[{x.Level}] {x.Category}: {x.Message} {x.Exception?.GetType().Name}"));

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, this);

    public void Dispose()
    {
    }

    private void add(ComplianceLogEntry entry)
    {
        lock (_entries)
        {
            _entries.Add(entry);
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly string _category;
        private readonly ComplianceLogCapture _parent;

        public CapturingLogger(string category, ComplianceLogCapture parent)
        {
            _category = category;
            _parent = parent;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            _parent.add(new ComplianceLogEntry(_category, logLevel, formatter(state, exception), exception));
        }
    }
}
