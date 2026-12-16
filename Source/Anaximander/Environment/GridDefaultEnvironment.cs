using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander.Eep;

/// <summary>
/// The grid's default environment (ADR 0066): the day cycle a region with no environment row of its own shows, resolved to its frame. Either read
/// from the grid (<see cref="FromAsset"/>) or the built-in transcription (<see cref="BuiltIn"/>), which is the same shared <see cref="EnvironmentFrame.Default"/>.
/// </summary>
internal sealed class DefaultEnvironment {
    internal DefaultEnvironment(DayCycle cycle, EnvironmentFrame frame, bool fromGrid) { Cycle = cycle; Frame = frame; FromGrid = fromGrid; }

    /// <summary>The cycle a stored cycle that cannot be used is replaced by (Halcyon reads such a cycle as NULL, the default).</summary>
    internal DayCycle Cycle { get; }
    /// <summary>The frame of a region with no environment of its own.</summary>
    internal EnvironmentFrame Frame { get; }
    /// <summary>True when read from the grid's asset server, false for the built-in fallback.</summary>
    internal bool FromGrid { get; }

    /// <summary>The built-in transcription of Halcyon's default; its frame is <see cref="EnvironmentFrame.Default"/>.</summary>
    internal static DefaultEnvironment BuiltIn => BuiltInValue.Value;
    private static readonly Lazy<DefaultEnvironment> BuiltInValue = new(() =>
        new DefaultEnvironment(HalcyonDefaultEnvironment.DayCycle, EnvironmentFrame.Default, fromGrid: false));

    /// <summary>
    /// The default from the bytes of the grid's default day cycle asset (the viewer's header line and LLSD notation, the same document the region
    /// database stores), read with the same bounds and rules as a stored cycle. Throws <see cref="LlsdFormatException"/> or
    /// <see cref="EnvironmentFormatException"/> for an unusable document. The frame's source hash covers the bytes, so a changed grid default
    /// is a different frame.
    /// </summary>
    internal static DefaultEnvironment FromAsset(byte[] bytes, CancellationToken cancellationToken = default) {
        if (bytes == null || bytes.Length == 0) throw new LlsdFormatException("The asset is empty.");
        if (bytes.Length > LlsdLimits.Settings.MaxBytes) throw new LlsdFormatException($"The asset is {bytes.Length} bytes, over the {LlsdLimits.Settings.MaxBytes}-byte limit.");
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new LlsdFormatException("The asset is not valid UTF-8 text."); }
        var cycle = DayCycle.FromLlsd(LlsdNotation.Parse(text, LlsdLimits.Settings, cancellationToken), cancellationToken);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Encoding.ASCII.GetBytes($"anax-eep-grid-default/{EnvironmentFrame.SchemaVersion}\n"));
        hasher.AppendData(bytes);
        var hash = hasher.GetHashAndReset();
        var frame = EnvironmentFrame.FromCycle(cycle, hash, overridesApplied: false).With(isDefault: true);
        return new DefaultEnvironment(cycle, frame, fromGrid: true);
    }
}

/// <summary>
/// Learns the grid's default environment from the grid (ADR 0066). Halcyon serves its default day cycle, with its water and sky, as a library
/// asset of a fixed id (<see cref="HalcyonDefaultEnvironment.AssetId"/>) in the asset server, and answers a region with no day cycle of its own with
/// it; this reads that asset once and keeps it (an asset id is immutable: the asset store never replaces one). When it cannot be read (no asset
/// source, missing, unreadable, over the limit or unusable) the built-in transcription answers and one warning names why; the failure is kept for
/// <see cref="RetryInterval"/> so a burst of renders shares one attempt and one warning, then asked again, so a grid that comes up later is followed.
/// Only the caller's cancellation propagates.
/// </summary>
internal sealed class GridDefaultEnvironment {
    /// <summary>How long a failed read is remembered before the grid is asked again.</summary>
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(60);
    internal static readonly Guid AssetId = Guid.Parse(HalcyonDefaultEnvironment.AssetId);
    /// <summary>The asset type of a settings asset (Halcyon <c>AssetType.Settings</c>, the viewers' <c>LLAssetType::AT_SETTINGS</c>).</summary>
    internal const int SettingsAssetType = 56;

    private readonly Func<Guid, CancellationToken, Task<(byte[] Bytes, int Type)?>> _read;
    private readonly Action<string> _warn, _info;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private DefaultEnvironment _loaded;
    private Task<DefaultEnvironment> _flight;
    private long _failedAt;
    private bool _failed;
    private volatile DefaultEnvironment _current = DefaultEnvironment.BuiltIn;

    /// <param name="read">Reads an asset: null for no asset source or a missing asset; throws for a read failure.</param>
    /// <param name="warn">Receives the warning of each use of the fallback.</param>
    /// <param name="info">Receives the one note that the grid's default was read.</param>
    internal GridDefaultEnvironment(Func<Guid, CancellationToken, Task<(byte[] Bytes, int Type)?>> read, Action<string> warn, TimeProvider clock = null,
            Action<string> info = null) {
        _read = read; _warn = warn ?? (_ => { }); _info = info; _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Tests: a default that is never read and never warns.</summary>
    internal static GridDefaultEnvironment Fixed(DefaultEnvironment value) {
        var fixedDefault = new GridDefaultEnvironment(null, null) { _loaded = value, _current = value };
        return fixedDefault;
    }

    /// <summary>The default most recently resolved (the built-in before any resolution), for a caller that cannot wait.</summary>
    internal DefaultEnvironment Current => _current;

    internal async Task<DefaultEnvironment> GetAsync(CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        Task<DefaultEnvironment> flight;
        lock (_gate) {
            if (_loaded != null) return _loaded;
            if (_failed && _clock.GetElapsedTime(_failedAt) < RetryInterval) return DefaultEnvironment.BuiltIn;
            // One read shared by every waiter; a waiter's cancellation abandons its wait, not the read.
            flight = _flight ??= Task.Run(LoadAsync, CancellationToken.None);
        }
        return await flight.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<DefaultEnvironment> LoadAsync() {
        string failure = null;
        DefaultEnvironment loaded = null;
        try {
            if (_read == null) failure = "no asset source is configured";
            else {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var asset = await _read(AssetId, deadline.Token).ConfigureAwait(false);
                if (asset is not { } found) failure = "the asset server has no such asset";
                else if (found.Type != SettingsAssetType) failure = $"the asset is of type {found.Type}, not a settings asset";
                else loaded = DefaultEnvironment.FromAsset(found.Bytes);
            }
        } catch (LlsdFormatException error) { failure = $"the asset is unreadable: {error.Message}"; }
        catch (EnvironmentFormatException error) { failure = $"the asset is not a usable day cycle: {error.Message}"; }
        catch (Exception error) when (error is not OutOfMemoryException) { failure = $"reading it failed ({error.GetType().Name})"; }
        lock (_gate) {
            _flight = null;
            if (loaded != null) { _loaded = loaded; _current = loaded; _failed = false; }
            else { _failed = true; _failedAt = _clock.GetTimestamp(); }
        }
        if (loaded != null) {
            _info?.Invoke($"The grid's default day cycle (asset {AssetId}) was read from the asset server; regions with no environment of their own follow it.");
            return loaded;
        }
        // The warning names why, and says what is drawn instead: a fallback that is only a number in a log is how water went flat unseen.
        _warn($"The grid's default day cycle (asset {AssetId}) cannot be used: {failure}. Regions with no environment of their own are drawn with the built-in transcription of Halcyon's default, which may differ from the grid's (next attempt in {RetryInterval.TotalSeconds:0} s).");
        return DefaultEnvironment.BuiltIn;
    }
}
