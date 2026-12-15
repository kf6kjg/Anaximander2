// DBHelpers.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2016 Richard Curtice
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.
using System;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace DataReader {
    public static class DBHelpers {
        private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(DBHelpers));

        public static string Normalize(string connectionString) {
            try {
                var builder = new MySqlConnectionStringBuilder(connectionString);
                if (!builder.ContainsKey("GuidFormat") && !builder.ContainsKey("OldGuids")) builder.GuidFormat = MySqlGuidFormat.Char36;
                builder.PersistSecurityInfo = false;
                return builder.ConnectionString;
            }
            catch (ArgumentException) { throw new DatabaseException("Invalid MySQL connection options; see database migration notes."); }
        }

        /// <summary>
        /// Opens a connection. The caller's cancellation ends the wait at once (a server that accepts the connection and never
        /// answers holds the driver's open until its connection timeout, past any render deadline); an open abandoned so is disposed when it ends,
        /// so a late success goes back to the pool, and a late failure is observed and logged at debug.
        /// </summary>
        internal static async Task<MySqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken) {
            var connection = new MySqlConnection(connectionString);
            var open = connection.OpenAsync(cancellationToken);
            try { await open.WaitAsync(cancellationToken).ConfigureAwait(false); return connection; }
            catch (MySqlException error) { await connection.DisposeAsync(); throw Failure(error); }
            catch when (!open.IsCompleted) {
                _ = open.ContinueWith(Abandoned, connection, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            // The open faulted between the caller's cancellation and the filter above; its fault is observed the same way.
            catch (OperationCanceledException) when (open.IsFaulted) { Abandoned(open, connection); throw; }
            catch { await connection.DisposeAsync(); throw; }
        }

        /// <summary>The end of an open abandoned by its caller's cancellation: a fault is observed and logged at debug, a cancellation logged,
        /// and the connection disposed whatever the end.</summary>
        internal static void Abandoned(Task open, object connection) {
            try {
                // Reading the exception observes it. Only its type and the server's error code are logged: a driver message may name the host or
                // user. MySqlConnector 2.6 reports a failure after its token was cancelled (a closed socket, a server error packet) as a
                // cancellation, so that is logged too.
                if (open.IsFaulted && open.Exception?.GetBaseException() is { } error)
                    LOG.Debug($"A database open abandoned by its caller's cancellation ended later with {error.GetType().Name}"
                        + (error is MySqlException mysql ? $" (code {mysql.Number})." : "."));
                else if (open.IsCanceled) LOG.Debug("A database open abandoned by its caller's cancellation ended later with its cancellation.");
            }
            finally { ((MySqlConnection)connection).Dispose(); }
        }

        internal static async Task<object> ScalarAsync(MySqlCommand command, CancellationToken cancellationToken) {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        internal static DatabaseException Failure(MySqlException error) =>
            new DatabaseException($"MySQL operation failed (code {error.Number}). Existing state is retained.");

        internal static MySqlCommand Command(MySqlConnection connection, string sql, int timeout) =>
            new MySqlCommand(sql, connection) { CommandTimeout = timeout };

        internal static T? Optional<T>(IDataRecord record, string name) where T : struct {
            var value = record[name];
            if (value is DBNull) return null;
            return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
        }
        internal static T Required<T>(IDataRecord record, string name) where T : struct =>
            Optional<T>(record, name) ?? throw new DatabaseException($"Required database field '{name}' is null.");
        internal static string Text(IDataRecord record, string name) => record[name] is DBNull ? null : Convert.ToString(record[name], CultureInfo.InvariantCulture);
        internal static Guid Id(IDataRecord record, string name) =>
            record[name] is Guid value ? value : Guid.TryParse(Text(record, name), out var parsed) ? parsed
            : throw new DatabaseException($"Invalid UUID field '{name}'.");
        internal static float Single(IDataRecord record, string name) {
            float value = (float)Finite(record,name);
            if (!float.IsFinite(value)) throw new DatabaseException($"Out-of-range geometry field '{name}'.");
            return value;
        }
        internal static double Finite(IDataRecord record, string name) {
            double value = Required<double>(record, name);
            if (!double.IsFinite(value)) throw new DatabaseException($"Non-finite database field '{name}'.");
            return value;
        }
    }
}
