using System.IO.Compression;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CraftConsole.Core.Models;

public partial class BackupJob : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public List<string> SourcePaths { get; set; } = [];
    public string DestinationPath { get; set; } = string.Empty;
    public CompressionLevel Compression { get; set; } = CompressionLevel.Optimal;
    public bool IsEnabled { get; set; } = true;

    // The server whose world this backs up. When it is running, a backup pauses
    // world saving around the zip so region files aren't copied half-written.
    public Guid? ServerId { get; set; }

    // Archives to keep after a successful run; null or 0 keeps everything.
    public int? KeepLast { get; set; }

    [ObservableProperty]
    private DateTimeOffset? _lastRun;
}
