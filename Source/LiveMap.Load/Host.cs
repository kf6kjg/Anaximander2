using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander.LiveMap.Load
{
    /// <summary>What a run records about the machine, from /proc (Linux only).</summary>
    public static class Host
    {
        [DllImport("libc")]
        private static extern long sysconf(int name);

        public static readonly double ClockTicksPerSecond = Math.Max(1, sysconf(2 /* _SC_CLK_TCK */));

        public static string LoadAvg() => Read("/proc/loadavg").Trim();

        private static string Read(string path)
        {
            try { return File.ReadAllText(path); } catch (Exception) { return ""; }
        }

        public static Dictionary<string, string> Describe()
        {
            string cpu = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal)) ?? "";
            string mem = File.ReadLines("/proc/meminfo").FirstOrDefault(l => l.StartsWith("MemTotal", StringComparison.Ordinal)) ?? "";
            string thp = Read("/sys/kernel/mm/transparent_hugepage/enabled").Trim();
            string governor = Read("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor").Trim();
            string os = File.ReadLines("/etc/os-release").FirstOrDefault(l => l.StartsWith("PRETTY_NAME=", StringComparison.Ordinal)) ?? "";
            return new Dictionary<string, string>
            {
                ["cpuModel"] = cpu.Contains(':') ? cpu.Substring(cpu.IndexOf(':') + 1).Trim() : cpu,
                ["logicalCpus"] = Environment.ProcessorCount.ToString(),
                ["memTotalMiB"] = (long.Parse(Regex.Match(mem, @"\d+").Value) / 1024).ToString(),
                ["os"] = os.Replace("PRETTY_NAME=", "").Trim('"'),
                ["kernel"] = Read("/proc/sys/kernel/osrelease").Trim(),
                ["runtime"] = RuntimeInformation.FrameworkDescription,
                ["cpuGovernor"] = governor,
                ["transparentHugepage"] = thp,
                ["clockTicksPerSecond"] = ClockTicksPerSecond.ToString(),
            };
        }

        /// <summary>
        /// Busy CPU time (all cores) in clock ticks, from /proc/stat: user, nice, system and steal. Hardware and software interrupt time is left out
        /// because it is mostly this run's own loopback traffic, which belongs to neither process.
        /// </summary>
        public static long SystemBusyTicks()
        {
            string line = File.ReadLines("/proc/stat").First();
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(long.Parse).ToArray();
            // user nice system idle iowait irq softirq steal (guest is inside user)
            return f[0] + f[1] + f[2] + (f.Length > 7 ? f[7] : 0);
        }

        public static long ProcessTicks(int pid)
        {
            string s = Read($"/proc/{pid}/stat");
            int close = s.LastIndexOf(')');
            if (close < 0) { return -1; }
            var f = s.Substring(close + 2).Split(' ');
            return long.Parse(f[11]) + long.Parse(f[12]); // utime, stime (fields 14 and 15)
        }

        public static int ProcessThreads(int pid)
        {
            string s = Read($"/proc/{pid}/stat");
            int close = s.LastIndexOf(')');
            if (close < 0) { return -1; }
            return int.Parse(s.Substring(close + 2).Split(' ')[17]); // field 20
        }

        public static (long Rss, long Hwm) ProcessMemory(int pid)
        {
            long rss = 0, hwm = 0;
            foreach (string line in Read($"/proc/{pid}/status").Split('\n'))
            {
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal)) { rss = long.Parse(Regex.Match(line, @"\d+").Value) * 1024; }
                else if (line.StartsWith("VmHWM:", StringComparison.Ordinal)) { hwm = long.Parse(Regex.Match(line, @"\d+").Value) * 1024; }
            }

            return (rss, hwm);
        }

        public static int ProcessFds(int pid)
        {
            try { return Directory.GetFileSystemEntries($"/proc/{pid}/fd").Length; } catch (Exception) { return -1; }
        }

        /// <summary>
        /// The load average and the busiest processes over one second (so not the lifetime averages ps shows): "load 1.2 1.9 3.0; busy 1.4 cores of 32: chrome(123)=0.30 ...".
        /// </summary>
        public static async Task<string> SnapshotAsync(IEnumerable<int> ignore = null)
        {
            var skip = new HashSet<int>(ignore ?? Array.Empty<int>());
            var first = ProcessTable();
            long busy0 = SystemBusyTicks();
            await Task.Delay(1000);
            var second = ProcessTable();
            long busy1 = SystemBusyTicks();
            var top = second.Where(kv => first.ContainsKey(kv.Key) && !skip.Contains(kv.Key))
                .Select(kv => (Pid: kv.Key, Name: kv.Value.Name, Cores: (kv.Value.Ticks - first[kv.Key].Ticks) / ClockTicksPerSecond))
                .OrderByDescending(x => x.Cores).Take(5).Where(x => x.Cores >= 0.01);
            return $"load {LoadAvg()}; busy {(busy1 - busy0) / ClockTicksPerSecond:0.00} cores of {Environment.ProcessorCount}: "
                + string.Join(" ", top.Select(x => $"{x.Name}({x.Pid})={x.Cores:0.00}"));
        }

        /// <summary>CPU ticks of every user-space process except those listed, since the previous table (kernel threads are left out: they carry this run's own network work).</summary>
        public static (Dictionary<int, long> Table, long Delta) OtherUserTicks(Dictionary<int, long> previous, IReadOnlyCollection<int> ignore)
        {
            var now = new Dictionary<int, long>();
            long delta = 0;
            foreach (var kv in ProcessTable())
            {
                if (kv.Key == 2 || kv.Value.Ppid == 2 || ignore.Contains(kv.Key)) { continue; }
                now[kv.Key] = kv.Value.Ticks;
                if (previous != null) { delta += kv.Value.Ticks - previous.GetValueOrDefault(kv.Key); }
            }

            return (now, delta);
        }

        private static Dictionary<int, (string Name, long Ticks, int Ppid)> ProcessTable()
        {
            var t = new Dictionary<int, (string, long, int)>();
            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out int pid)) { continue; }
                try
                {
                    string s = File.ReadAllText(dir + "/stat");
                    int open = s.IndexOf('('), close = s.LastIndexOf(')');
                    var f = s.Substring(close + 2).Split(' ');
                    t[pid] = (s.Substring(open + 1, close - open - 1), long.Parse(f[11]) + long.Parse(f[12]), int.Parse(f[1]));
                }
                catch (Exception) { /* the process ended */ }
            }

            return t;
        }
    }

    /// <summary>The relay as an operator runs it: the published DLL in its own process (optionally pinned to CPUs), configured by a TOML file.</summary>
    public sealed class RelayProcess
    {
        private readonly Process _p;
        private readonly ConcurrentQueue<string> _lines = new ConcurrentQueue<string>();

        private RelayProcess(Process p) => _p = p;

        public int Pid => _p.Id;
        public bool HasExited => _p.HasExited;
        public IReadOnlyList<string> Lines => _lines.ToArray();
        public Uri BaseUri { get; private set; }

        [DllImport("libc", SetLastError = true)]
        private static extern int kill(int pid, int sig);

        public static RelayProcess Start(string dll, string config, string workingDirectory, string cpus, string gc)
        {
            string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (string.IsNullOrEmpty(dotnet) || !File.Exists(dotnet)) { dotnet = Environment.ProcessPath ?? "dotnet"; }
            var psi = new ProcessStartInfo(string.IsNullOrEmpty(cpus) ? dotnet : "taskset")
            {
                WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            if (!string.IsNullOrEmpty(cpus)) { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(cpus); psi.ArgumentList.Add(dotnet); }
            psi.ArgumentList.Add(dll);
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(config);
            foreach (string k in psi.Environment.Keys.Where(k => k.StartsWith("ANAX_RELAY", StringComparison.OrdinalIgnoreCase) || k.StartsWith("DOTNET_gc", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                psi.Environment.Remove(k);
            }

            if (gc == "server") { psi.Environment["DOTNET_gcServer"] = "1"; }
            else if (gc == "workstation") { psi.Environment["DOTNET_gcServer"] = "0"; }
            var p = new Process { StartInfo = psi };
            var r = new RelayProcess(p);
            p.OutputDataReceived += (_, e) => { if (e.Data != null) { r._lines.Enqueue(e.Data); } };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) { r._lines.Enqueue(e.Data); } };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            return r;
        }

        public async Task WaitForListenAsync(int timeoutMs = 20000)
        {
            var rx = new Regex(@"listening on (http://[0-9.]+:[0-9]+/)");
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                var hit = _lines.FirstOrDefault(l => rx.IsMatch(l));
                if (hit != null)
                {
                    BaseUri = new Uri(rx.Match(hit).Groups[1].Value.Replace("http://", "ws://"));
                    return;
                }

                if (_p.HasExited) { throw new InvalidOperationException("the relay exited at start: " + string.Join("\n", _lines)); }
                await Task.Delay(50);
            }

            throw new TimeoutException("the relay did not start: " + string.Join("\n", _lines));
        }

        public void Signal(int sig) => kill(_p.Id, sig);

        public async Task<int?> StopAsync(int timeoutMs = 20000)
        {
            if (_p.HasExited) { return _p.ExitCode; }
            Signal(15);
            try
            {
                await _p.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
                _p.WaitForExit();
                return _p.ExitCode;
            }
            catch (TimeoutException)
            {
                Kill();
                return null;
            }
        }

        public void Kill()
        {
            try { if (!_p.HasExited) { _p.Kill(entireProcessTree: true); _p.WaitForExit(5000); } } catch (Exception) { }
        }
    }
}
