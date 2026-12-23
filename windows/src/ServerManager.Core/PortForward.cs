using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ServerManager {
public sealed class PortForward {
    public string id { get; set; }
    public string alias { get; set; }
    public string localAddress { get; set; }
    public int localPort { get; set; }
    public string remoteAddress { get; set; }
    public int remotePort { get; set; }
    public int processId { get; set; }
    public long processStartTicks { get; set; }
    public string state { get; set; }
    public string startedUtc { get; set; }
}

public static class Forwarding {
    static string DirectoryPath(Store store) { return Path.Combine(store.Root, "forwards"); }
    static string RecordPath(Store store, string id) { return Path.Combine(DirectoryPath(store), id + ".json"); }
    static string EventName(string id) { return "Local\\ServerManager.Forward." + id; }
    static void ValidatePort(int port, string field) { if (port < 1 || port > 65535) throw new AccessException("INVALID_PORT", field + "须在 1–65535 之间。", "request"); }
    static PortForward Read(Store store, string path) { try { return Store.Parse<PortForward>(File.ReadAllText(path, Encoding.UTF8)); } catch { return null; } }
    static bool IsRunning(PortForward map) {
        if (map == null || map.processId < 1 || map.processStartTicks < 1) return false;
        try { using (var process = Process.GetProcessById(map.processId)) return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == map.processStartTicks; }
        catch { return false; }
    }
    static List<PortForward> ListUnlocked(Store store, bool clean) {
        var dir = DirectoryPath(store); if (!Directory.Exists(dir)) return new List<PortForward>();
        var maps = new List<PortForward>();
        foreach (var path in Directory.GetFiles(dir, "*.json")) {
            var map = Read(store, path);
            if (map != null && IsRunning(map)) maps.Add(map);
            else if (map != null && map.processId == 0) { DateTime created; if (DateTime.TryParse(map.startedUtc, out created) && DateTime.UtcNow - created.ToUniversalTime() < TimeSpan.FromSeconds(25)) maps.Add(map); else if (clean) try { File.Delete(path); } catch { } }
            else if (clean) try { File.Delete(path); } catch { }
        }
        return maps.OrderBy(m => m.localPort).ToList();
    }
    public static List<PortForward> List(Store store) { using (store.Lock()) return ListUnlocked(store, true); }
    static bool CanBind(int port) {
        TcpListener listener = null;
        try { listener = new TcpListener(IPAddress.Loopback, port); listener.Server.ExclusiveAddressUse = true; listener.Start(); return true; }
        catch (SocketException) { return false; }
        finally { if (listener != null) try { listener.Stop(); } catch { } }
    }
    public static PortForward Start(Store store, string alias, int localPort, int remotePort) {
        Store.ValidateAlias(alias); ValidatePort(localPort, "本地端口"); ValidatePort(remotePort, "服务器端口");
        var profile = store.Read(alias); Store.Validate(profile);
        var map = new PortForward { id = Guid.NewGuid().ToString("N"), alias = alias, localAddress = "127.0.0.1", localPort = localPort, remoteAddress = "127.0.0.1", remotePort = remotePort, state = "starting", startedUtc = DateTime.UtcNow.ToString("o") };
        using (store.Lock()) {
            Store.PrivateDirectory(DirectoryPath(store));
            var current = ListUnlocked(store, true);
            var same = current.FirstOrDefault(m => m.alias == alias && m.localPort == localPort && m.remotePort == remotePort);
            if (same != null) { if (same.processId == 0) throw new AccessException("FORWARD_STARTING", "相同映射正在启动，请稍后再启动。", "forward"); return same; }
            if (current.Any(m => m.localPort == localPort)) throw new AccessException("LOCAL_PORT_IN_USE", "本地端口 " + localPort + " 已由另一条映射占用。", "forward");
            if (!CanBind(localPort)) throw new AccessException("LOCAL_PORT_IN_USE", "本地端口 " + localPort + " 已被占用。", "forward");
            Store.AtomicWrite(RecordPath(store, map.id), Store.Json(map));
        }
        using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(map.id))) {
            var start = new ProcessStartInfo(Path.Combine(Engine.Bin, "server-access.exe"), Engine.Args(new[] { "forward-worker", map.id, alias, localPort.ToString(), remotePort.ToString(), store.Root })) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            Process worker = null;
            try {
                worker = Process.Start(start);
                var stdout = worker.StandardOutput.ReadToEndAsync(); var stderr = worker.StandardError.ReadToEndAsync();
                if (!ready.WaitOne(18000)) {
                    if (!worker.HasExited) KillTree(worker.Id);
                    worker.WaitForExit(5000);
                    var detail = worker.HasExited ? (stdout.Result + stderr.Result) : "";
                    var failure = detail.Length == 0 ? null : Store.Parse<Result>(detail.Trim());
                    using (store.Lock()) { try { File.Delete(RecordPath(store, map.id)); } catch { } }
                    if (failure != null) throw new AccessException(failure.code, failure.message, failure.stage);
                    throw new AccessException("FORWARD_START_FAILED", "SSH 隧道未能在 18 秒内就绪；请检查服务器连接和认证。", "forward");
                }
                var running = Read(store, RecordPath(store, map.id));
                if (running == null || !IsRunning(running)) throw new AccessException("FORWARD_START_FAILED", "隧道进程未能保持运行。", "forward");
                return running;
            } catch {
                if (worker != null && !worker.HasExited) KillTree(worker.Id);
                using (store.Lock()) { try { File.Delete(RecordPath(store, map.id)); } catch { } }
                throw;
            }
        }
    }
    static void KillTree(int pid) { try { using (var killer = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), "/PID " + pid + " /T /F") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })) killer.WaitForExit(10000); } catch { } }
    public static bool Stop(Store store, string id) {
        if (String.IsNullOrWhiteSpace(id) || id.Length != 32 || id.Any(c => !Uri.IsHexDigit(c))) throw new AccessException("INVALID_FORWARD_ID", "映射 ID 格式无效。", "request");
        PortForward map;
        using (store.Lock()) { map = Read(store, RecordPath(store, id)); if (map != null && map.processId == 0) throw new AccessException("FORWARD_STARTING", "映射正在启动，暂时无法停止；等待启动结果后再试。", "forward"); if (map == null || !IsRunning(map)) { try { File.Delete(RecordPath(store, id)); } catch { } return false; } }
        KillTree(map.processId);
        for (int i = 0; i < 50 && IsRunning(map); i++) Thread.Sleep(100);
        if (IsRunning(map)) throw new AccessException("FORWARD_STOP_FAILED", "映射进程仍在运行，请稍后重试。", "forward");
        using (store.Lock()) { try { File.Delete(RecordPath(store, id)); } catch { } }
        return true;
    }
    public static int StopAll(Store store) { var maps = List(store); int stopped = 0; foreach (var map in maps) if (Stop(store, map.id)) stopped++; return stopped; }
    public static int WorkerFromRoot(string root, string id, string alias, int localPort, int remotePort) { return Worker(new Store(root, "ServerManager/"), id, alias, localPort, remotePort); }
    public static int Worker(Store store, string id, string alias, int localPort, int remotePort) {
        if (String.IsNullOrWhiteSpace(id) || id.Length != 32 || id.Any(c => !Uri.IsHexDigit(c))) throw new AccessException("INVALID_FORWARD_ID", "映射 ID 格式无效。", "request");
        try {
            Store.ValidateAlias(alias); ValidatePort(localPort, "本地端口"); ValidatePort(remotePort, "服务器端口");
            var profile = store.Read(alias); Store.Validate(profile); var dir = Engine.TempHosts(profile); var secrets = store.LoadSecrets(profile);
            try {
                using (var ask = new Askpass(profile, secrets)) {
                    var args = Engine.Options(profile, Path.Combine(dir, "known_hosts"), false, true);
                    args.AddRange(new[] { "-N", "-o", "ExitOnForwardFailure=yes", "-o", "GatewayPorts=no", "-L", "127.0.0.1:" + localPort + ":127.0.0.1:" + remotePort, profile.Host });
                    var info = Engine.StartInfo(Engine.Ssh("ssh"), args); Engine.ConfigureAskpass(info, ask);
                    using (var ssh = new Process { StartInfo = info }) {
                        ssh.Start(); var stdout = ssh.StandardOutput.ReadToEndAsync(); var stderr = ssh.StandardError.ReadToEndAsync();
                        bool bound = false;
                        for (int i = 0; i < 150; i++) {
                            if (ssh.HasExited) break;
                            if (!CanBind(localPort)) { bound = true; break; }
                            Thread.Sleep(100);
                        }
                        if (!bound) { if (!ssh.HasExited) try { ssh.Kill(); } catch { } ssh.WaitForExit(); var diagnostic = secrets.Redact(stderr.Result + stdout.Result).Trim(); var error = diagnostic.ToLowerInvariant(); if (error.Contains("address already in use") || error.Contains("cannot listen")) throw new AccessException("LOCAL_PORT_IN_USE", "本地端口 " + localPort + " 已被占用。", "forward"); if (error.Contains("host key verification failed")) throw new AccessException("HOST_KEY_MISMATCH", "主机密钥与已确认记录不一致，隧道已拒绝。", "host-key"); if (error.Contains("permission denied")) throw new AccessException("AUTH_REJECTED", "服务器拒绝 SSH 认证，隧道未启动。", "ssh"); if (diagnostic.Length > 400) diagnostic = diagnostic.Substring(0, 400); throw new AccessException("FORWARD_CONNECT_FAILED", "SSH 隧道连接失败；请检查网络、服务器端口和主机密钥。" + (diagnostic.Length == 0 ? "" : "\n" + diagnostic), "forward"); }
                        var process = Process.GetCurrentProcess(); var map = new PortForward { id = id, alias = alias, localAddress = "127.0.0.1", localPort = localPort, remoteAddress = "127.0.0.1", remotePort = remotePort, processId = process.Id, processStartTicks = process.StartTime.ToUniversalTime().Ticks, state = "running", startedUtc = DateTime.UtcNow.ToString("o") }; process.Dispose();
                        using (store.Lock()) Store.AtomicWrite(RecordPath(store, id), Store.Json(map));
                        using (var ready = EventWaitHandle.OpenExisting(EventName(id))) ready.Set();
                        ssh.WaitForExit(); Task.WaitAll(new[] { stdout, stderr }, 5000); return ssh.ExitCode;
                    }
                }
            } finally { secrets.Clear(); try { Directory.Delete(dir, true); } catch { } }
        } catch (AccessException ex) { Console.WriteLine(Store.Json(Result.Error(ex.Stage, ex.Code, ex.Message))); return 1; }
        finally { using (store.Lock()) { var path = RecordPath(store, id); var map = Read(store, path); if (map == null || map.id == id) try { File.Delete(path); } catch { } } }
    }
}
}
