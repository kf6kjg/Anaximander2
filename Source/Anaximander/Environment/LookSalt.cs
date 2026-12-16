using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Anaximander.Eep;

/// <summary>
/// The per-installation secret that keys the look values' jitter (ADR 0069). A shipped look value is its quantized code moved by -1, 0 or +1
/// steps; the step of a value is a keyed hash of the salt, the value's field name and position, and the value's own quantized code, so it
/// depends on nothing else. Without the secret the step could be recomputed from public information (the code is open, the field name and the
/// code are public, and a setting's code is found by trying candidates), and the jitter would undo itself. The salt is 32 bytes derived from the
/// private database configuration (<see cref="FromConfiguration"/>), kept as a pinned copy in a private file beside the processed data store (ADR 0025)
/// when there is one, never logged, never published and never part of a published name. A fresh store is seeded with the derived salt, never with a
/// random one, so two renders of one grid and configuration agree whatever store they start from (ADR 0069, amended).
/// <see cref="ToString"/> hides it, and only <see cref="Fingerprint"/>, a one-way keyed hash, enters a private reuse key.
/// </summary>
internal sealed class LookSalt {
    internal const int Size = 32;
    /// <summary>The salt file's name, beside the processed store's lock file.</summary>
    internal const string FileName = ".anaximander.look-salt";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("anax-look-salt/1\n");
    private readonly byte[] _key;

    internal LookSalt(ReadOnlySpan<byte> key) {
        if (key.Length != Size) throw new ArgumentException($"A look salt is {Size} bytes.", nameof(key));
        _key = key.ToArray();
    }

    /// <summary>The step, -1, 0 or +1 (one byte of a keyed hash modulo 3, the distribution ADR 0064 set), of the value at position
    /// <paramref name="index"/> of the field <paramref name="label"/> whose quantized code is <paramref name="code"/>: nothing else enters it.</summary>
    internal int Step(string label, int index, int code) {
        var input = new byte[Encoding.ASCII.GetByteCount(label) + 1 + 8];
        int at = Encoding.ASCII.GetBytes(label, input);
        input[at++] = (byte)'\n';
        BitConverter.TryWriteBytes(input.AsSpan(at), index); // little endian on every supported platform
        BitConverter.TryWriteBytes(input.AsSpan(at + 4), code);
        return HMACSHA256.HashData(_key, input)[0] % 3 - 1;
    }

    /// <summary>A one-way digest that changes when the salt does, for a private reuse key (a region's 3D tiles carry look values, so a new salt
    /// must bake them again). It reveals nothing of the salt.</summary>
    internal string Fingerprint =>
        Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes("anax-look-salt-fingerprint/1")))[..16].ToLowerInvariant();

    public override string ToString() => nameof(LookSalt);

    private static readonly byte[] DerivationInfo = Encoding.ASCII.GetBytes("anaximander look salt v1");

    /// <summary>
    /// The salt of an installation with no processed store (ADR 0069): HKDF-SHA256 over the private configuration it is given (the database connection
    /// strings, each length-prefixed), with the fixed info label "anaximander look salt v1". The strings are private and stable per installation, so
    /// the salt is stable across runs with nothing stored; they are used here and never kept, logged or published. Changing them (a new database
    /// password, say) gives a new salt, so the look file is renamed once.
    /// </summary>
    internal static LookSalt FromConfiguration(params string[] privateConfiguration) {
        ArgumentNullException.ThrowIfNull(privateConfiguration);
        using var material = new MemoryStream();
        foreach (string value in privateConfiguration) {
            var bytes = Encoding.UTF8.GetBytes(value ?? "");
            material.Write(BitConverter.GetBytes(bytes.Length));
            material.Write(bytes);
        }
        return new LookSalt(HKDF.DeriveKey(HashAlgorithmName.SHA256, material.ToArray(), Size, salt: null, info: DerivationInfo));
    }

    /// <summary>The installation's salt: with a processed store, the copy kept in <paramref name="privateFolder"/> (ADR 0025), seeded from
    /// <paramref name="privateConfiguration"/> when there is none; with no store, the one derived from the configuration. Either way a fresh start
    /// of the same configuration has the same salt.</summary>
    internal static LookSalt Resolve(string privateFolder, Action<string> warn, params string[] privateConfiguration) =>
        privateFolder != null ? LoadOrCreate(privateFolder, warn, FromConfiguration(privateConfiguration)) : FromConfiguration(privateConfiguration);

    /// <summary>
    /// The salt kept in <paramref name="directory"/>, created from <paramref name="seed"/> (the configuration's derived salt) if there is none, so a
    /// pinned copy survives a later change of the configuration (a new database password). A missing, short, damaged or unreadable file is replaced
    /// by the seed with one warning that says every content address that depends on it may change once (the look file's name and the 3D tiles that
    /// carry look values); a directory that cannot be written leaves the seed in use for this run, with the same warning. The warning never carries the salt.
    /// </summary>
    internal static LookSalt LoadOrCreate(string directory, Action<string> warn, LookSalt seed) {
        ArgumentNullException.ThrowIfNull(seed);
        string path = null;
        string reason;
        try {
            path = Path.Combine(Path.GetFullPath(directory), FileName);
            if (!File.Exists(path)) reason = "is missing";
            else {
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length == Magic.Length + Size && bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic)) return new LookSalt(bytes.AsSpan(Magic.Length));
                reason = "is damaged";
            }
        }
        catch (Exception error) when (IsFileError(error)) {
            reason = "is unreadable";
        }
        var salt = seed;
        string kept;
        try {
            if (path == null) throw new IOException("No usable directory.");
            string folder = Path.GetDirectoryName(path);
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
            else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string temporary = Path.Combine(folder, $".anax-{Guid.NewGuid():N}.tmp");
            try {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(temporary, options)) {
                    stream.Write(Magic);
                    stream.Write(salt._key);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            kept = "It was derived from the database configuration and is kept for later runs.";
        }
        catch (Exception error) when (IsFileError(error)) {
            kept = $"It was derived from the database configuration and is used for this run only because it could not be saved ({error.GetType().Name}).";
        }
        warn?.Invoke($"The private look salt in '{directory}' {reason}. {kept} Every content address that depends on it changes once if the salt differs from the last one: the 3D look file's name and the 3D tiles that carry look values.");
        return salt;
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException;
}
