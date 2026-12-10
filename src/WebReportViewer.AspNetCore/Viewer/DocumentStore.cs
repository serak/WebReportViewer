using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WebReportViewer.Engine;

namespace WebReportViewer.Viewer;

/// <summary>A report that was rendered for one viewer, kept on disk until it expires.</summary>
internal sealed class RptDocument
{
    private long _lastAccessTicks = DateTime.UtcNow.Ticks;

    public required string Id { get; init; }

    public required string Directory { get; init; }

    /// <summary>File name offered for downloads, without extension.</summary>
    public required string FileBaseName { get; init; }

    /// <summary>The request that produced the document; replayed to export other formats.</summary>
    public required RptExportRequest Request { get; init; }

    /// <summary>The signed-in user that rendered it, or null for anonymous.</summary>
    public string? Owner { get; init; }

    /// <summary>Finished or running exports by format key.</summary>
    public ConcurrentDictionary<string, Lazy<Task<string>>> Exports { get; } = new(StringComparer.OrdinalIgnoreCase);

    public DateTime LastAccessUtc => new(Interlocked.Read(ref _lastAccessTicks), DateTimeKind.Utc);

    public void Touch() => Interlocked.Exchange(ref _lastAccessTicks, DateTime.UtcNow.Ticks);
}

/// <summary>Holds rendered documents and deletes them when they have not been used for a while.</summary>
internal sealed class DocumentStore : IDisposable
{
    private const string Area = "documents";

    private readonly ConcurrentDictionary<string, RptDocument> _documents = new();
    private readonly TimeSpan _lifetime;
    private readonly ILogger<DocumentStore> _logger;
    private readonly TempDirectory _root;
    private readonly Timer _sweeper;

    public DocumentStore(IOptions<RptViewerOptions> options, ILogger<DocumentStore> logger)
    {
        _lifetime = options.Value.DocumentLifetime;
        _logger = logger;

        TempDirectory.SweepStale(Area, TimeSpan.FromHours(6));
        _root = new TempDirectory(Area);
        _sweeper = new Timer(_ => Sweep(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>Reserves an id and an empty folder for a document that is about to be rendered.</summary>
    public (string Id, string Directory) Allocate()
    {
        string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string directory = Path.Combine(_root.Path, id);
        Directory.CreateDirectory(directory);
        return (id, directory);
    }

    public void Add(RptDocument document) => _documents[document.Id] = document;

    public void Discard(string directory) => TempDirectory.TryDelete(directory);

    /// <summary>Finds a document. A document rendered by a signed-in user is visible to that user only.</summary>
    public RptDocument? Find(string id, string? user)
    {
        if (!_documents.TryGetValue(id, out RptDocument? document) ||
            !string.Equals(document.Owner, user, StringComparison.Ordinal))
        {
            return null;
        }

        document.Touch();
        return document;
    }

    public void Dispose()
    {
        _sweeper.Dispose();
        _documents.Clear();
        _root.Dispose();
    }

    private void Sweep()
    {
        DateTime cutoff = DateTime.UtcNow - _lifetime;
        foreach (RptDocument document in _documents.Values)
        {
            if (document.LastAccessUtc < cutoff && _documents.TryRemove(document.Id, out _))
            {
                _logger.LogDebug("Report document {Id} expired.", document.Id);
                TempDirectory.TryDelete(document.Directory);
            }
        }
    }
}
