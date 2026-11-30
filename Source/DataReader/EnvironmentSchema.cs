using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Configuration;
using MySqlConnector;

namespace DataReader {
    /// <summary>What a probe of the region databases found (ADR 0048).</summary>
    /// <param name="Present">At least one probed region database has the <c>region_environment</c> table.</param>
    /// <param name="Endpoints">How many distinct region database endpoints the current members use.</param>
    /// <param name="Failures">Sanitized causes (never a connection string or a driver message) of endpoints that could not be probed.</param>
    public sealed record EnvironmentSchemaResult(bool Present, int Endpoints, IReadOnlyList<string> Failures);

    /// <summary>
    /// A read-only, cancellable check for the EEP schema: does a region database have Halcyon's <c>region_environment</c> table (rdb upgrade 2)?
    /// It asks with <c>SELECT 1 FROM region_environment LIMIT 0</c>, the same privilege and the same missing-table error (1146) as the environment
    /// read itself, rather than <c>information_schema</c>, which lists only what the account may see and so would call a table the account cannot
    /// read absent. Any other error, including a missing SELECT grant (1142), is a failure, never "absent". A table found is remembered per
    /// endpoint (server, port and schema); a table not found, or an endpoint that failed, is asked again at the next probe (ADR 0048).
    /// </summary>
    public sealed class EnvironmentSchema {
        private const int NoSuchTable = 1146;
        private readonly int _timeout;
        private readonly Func<string, CancellationToken, Task<bool>> _tableExists;
        private readonly ConcurrentDictionary<string, bool> _found = new();

        /// <param name="timeoutSeconds">Deadline of each endpoint's check (the database command timeout).</param>
        /// <param name="tableExists">Test seam: answers for one connection string; null queries MySQL. Throwing is a failure for that endpoint.</param>
        public EnvironmentSchema(int timeoutSeconds = 30, Func<string, CancellationToken, Task<bool>> tableExists = null) {
            if (timeoutSeconds < 1 || timeoutSeconds > 3600) throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
            _timeout = timeoutSeconds;
            _tableExists = tableExists ?? QueryAsync;
        }

        /// <summary>
        /// Checks each distinct endpoint of <paramref name="routes"/> (in a fixed order, stopping at the first that has the table). Caller cancellation
        /// propagates as <see cref="OperationCanceledException"/>; a database failure or deadline is reported in the result, not thrown.
        /// </summary>
        public async Task<EnvironmentSchemaResult> ProbeAsync(IEnumerable<string> routes, CancellationToken cancellationToken = default) {
            var endpoints = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (string route in routes.Where(r => !string.IsNullOrWhiteSpace(r))) endpoints.TryAdd(EndpointKey(route), route);
            if (endpoints.Keys.Any(key => _found.ContainsKey(key))) return new EnvironmentSchemaResult(true, endpoints.Count, Array.Empty<string>());
            var failures = new List<string>();
            foreach (var (key, route) in endpoints) {
                cancellationToken.ThrowIfCancellationRequested();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(_timeout));
                try {
                    if (await _tableExists(route, deadline.Token).ConfigureAwait(false)) {
                        _found[key] = true;
                        return new EnvironmentSchemaResult(true, endpoints.Count, Array.Empty<string>());
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { failures.Add($"a region database did not answer within {_timeout} s"); }
                catch (DatabaseException error) { failures.Add(error.Message); }
                catch (Exception error) when (error is not OperationCanceledException) { failures.Add($"unexpected {error.GetType().Name}"); }
            }
            return new EnvironmentSchemaResult(false, endpoints.Count, failures.Distinct().ToArray());
        }

        // Endpoint identity: where the schema lives. Credentials and options do not change what the schema contains, and are never logged.
        private static string EndpointKey(string route) {
            try { var b = new MySqlConnectionStringBuilder(route); return $"{b.Server}|{b.Port}|{b.Database}"; }
            catch (ArgumentException) { throw new DatabaseException("Invalid region database connection options."); }
        }

        private async Task<bool> QueryAsync(string route, CancellationToken cancellationToken) {
            try {
                await using var connection = await DBHelpers.OpenAsync(route, cancellationToken).ConfigureAwait(false);
                await using var command = DBHelpers.Command(connection, "SELECT 1 FROM region_environment LIMIT 0", _timeout);
                await DBHelpers.ScalarAsync(command, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (MySqlException error) when (error.Number == NoSuchTable) { return false; }
            catch (MySqlException error) { throw DBHelpers.Failure(error); }
        }
    }

    /// <summary>
    /// The resolved <c>[Environment] Enabled</c>: the one boolean the renderer and the update scheduler read, so neither probes (ADR 0048).
    /// An explicit setting is fixed. <c>auto</c> is false until resolved, then true when at least one distinct region database has the
    /// <c>region_environment</c> table. When no database could be asked it is false for now, one warning names the cause, and the next
    /// <see cref="ResolveAsync"/> (the server's membership refresh) asks again.
    /// </summary>
    public sealed class EnvironmentSwitch {
        private readonly AutoBool _setting;
        private readonly Func<CancellationToken, Task<EnvironmentSchemaResult>> _probe;
        private readonly Action<string> _info, _warn;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile bool _enabled;
        private volatile string _reason = "auto: not resolved yet";
        private string _lastLogged, _lastWarned;

        public EnvironmentSwitch(AutoBool setting, Func<CancellationToken, Task<EnvironmentSchemaResult>> probe, Action<string> info = null, Action<string> warn = null) {
            _setting = setting;
            _probe = probe;
            _info = info ?? (_ => { });
            _warn = warn ?? (_ => { });
            if (setting.Explicit is bool value) { _enabled = value; _reason = "explicit"; }
            else if (probe == null) throw new ArgumentNullException(nameof(probe));
        }

        /// <summary>A switch with nothing to ask. An <c>auto</c> setting is false, as before it is resolved.</summary>
        public static EnvironmentSwitch FromSetting(AutoBool setting) =>
            new(setting, setting.IsAuto ? _ => Task.FromResult(new EnvironmentSchemaResult(false, 0, Array.Empty<string>())) : null);

        public bool Enabled => _enabled;
        /// <summary>Why <see cref="Enabled"/> has its value: explicit, or the auto finding.</summary>
        public string Reason => _reason;

        /// <summary>
        /// Resolves an <c>auto</c> setting by probing; does nothing else for an explicit one beyond its one log line. Never throws except
        /// for the caller's cancellation. Logs one info line per change of value or reason, and one warning per distinct failure cause.
        /// </summary>
        public async Task ResolveAsync(CancellationToken cancellationToken = default) {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try {
                if (_setting.IsAuto) {
                    EnvironmentSchemaResult result;
                    try { result = await _probe(cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { result = new(false, 0, new[] { "the probe timed out" }); }
                    catch (OperationCanceledException) { throw; }
                    catch (DatabaseException error) { result = new(false, 0, new[] { error.Message }); }
                    catch (Exception error) { result = new(false, 0, new[] { $"unexpected {error.GetType().Name}" }); }
                    _enabled = result.Present;
                    _reason = result.Present ? "auto: region database has region_environment"
                        : result.Failures.Count > 0 ? "auto: could not probe the region databases, so not enabled for now"
                        : result.Endpoints == 0 ? "auto: no region database to probe, so not enabled for now" : "auto: no EEP schema found";
                    string cause = string.Join("; ", result.Failures);
                    if (!result.Present && result.Failures.Count > 0 && cause != _lastWarned) {
                        _lastWarned = cause;
                        _warn($"[Environment] Enabled = auto: the region databases could not be checked for the region_environment table ({cause}); environments stay off for now and the check is repeated at the next membership refresh.");
                    }
                    else if (result.Present || result.Failures.Count == 0) _lastWarned = null;
                }
                string line = $"[Environment] Enabled resolved to {(_enabled ? "true" : "false")} ({_reason}).";
                if (line != _lastLogged) { _lastLogged = line; _info(line); }
            }
            finally { _gate.Release(); }
        }
    }
}
