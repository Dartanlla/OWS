using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using OWSData.Repositories.Interfaces;
using OWSData.Models.Composites;
using OWSShared.Interfaces;
using OWSShared.Options;
using OWSShared.RequestPayloads;
using Serilog;

namespace OWSInstanceLauncher.Services;

internal sealed class ManagedZoneServers : IInstanceLauncherJob
{
    private readonly Guid launcherGuid;
    private readonly Guid runId = Guid.NewGuid();
    private readonly OWSInstanceLauncherOptions options;
    private readonly IHttpClientFactory clients;
    private readonly IOWSInstanceLauncherDataRepository launcherData;
    private readonly string processJournal;
    private readonly Dictionary<int, Child> processes = new();
    private readonly object sync = new();
    private readonly string credential = Environment.GetEnvironmentVariable(ServerCredentials.LauncherVariable);
    private Timer timer;
    private FileStream launcherLock;
    private bool registered;
    private bool ownsHost;
    private bool disposed;
    private long leaseRenewedAt;

    public ManagedZoneServers(IWritableOptions<OWSInstanceLauncherOptions> launcherOptions, IHttpClientFactory clients,
        IOWSInstanceLauncherDataRepository launcherData)
    {
        options = launcherOptions.Value;
        if (string.IsNullOrEmpty(options.LauncherGuid))
        {
            launcherGuid = Guid.NewGuid();
            launcherOptions.Update(settings => settings.LauncherGuid = launcherGuid.ToString("D"));
        }
        else
            launcherGuid = Guid.Parse(options.LauncherGuid);
        this.clients = clients;
        this.launcherData = launcherData;
        var applicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var directory = Path.Combine(string.IsNullOrEmpty(applicationData) ? Path.GetTempPath() : applicationData,
            "OWS", "InstanceLauncher", Guid.Parse(options.OWSAPIKey).ToString("D"), launcherGuid.ToString("D"));
        Directory.CreateDirectory(directory);
        processJournal = Path.GetFullPath(Path.Combine(directory, "processes.json"));
    }

    public void DoWork()
    {
        launcherLock = File.Open(processJournal + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            RecoverChildren();
            timer = new Timer(_ => Tick(), null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        }
        catch
        {
            launcherLock.Dispose();
            throw;
        }
    }

    private void RecoverChildren()
    {
        if (!File.Exists(processJournal))
            return;
        var previous = JsonSerializer.Deserialize<ChildIdentity[]>(File.ReadAllText(processJournal));
        foreach (var identity in previous)
        {
            try
            {
                using var process = Process.GetProcessById(identity.Id);
                if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == identity.StartTicks)
                {
                    Log.Information("Stopping leftover zone instance process {ProcessId}", identity.Id);
                    StopProcess(process);
                }
            }
            catch (ArgumentException)
            {
                // The old process has already exited.
            }
        }
        SaveChildren();
    }

    private void SaveChildren()
    {
        var temporary = processJournal + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(processes.Values.Select(child => child.Identity).ToArray()));
        File.Move(temporary, processJournal, overwrite: true);
    }

    private void Tick()
    {
        if (!Monitor.TryEnter(sync))
            return;
        try
        {
            if (disposed)
                return;
            if (!registered)
                registered = Register();
            if (!registered)
                return;

            foreach (var (id, child) in processes.ToArray())
            {
                if (!child.Process.HasExited)
                    continue;
                Log.Warning("Zone instance {InstanceId} exited with code {ExitCode}", id, child.Process.ExitCode);
                child.Process.Dispose();
                processes.Remove(id);
                SaveChildren();
            }

            var leaseRequestStarted = Environment.TickCount64;
            var result = Reconcile(stopping: false);
            if (result == null)
                return;
            ownsHost = true;
            leaseRenewedAt = leaseRequestStarted;
            launcherData.SetWorldServerID(result.WorldServerId);
            foreach (var command in result.Instances)
            {
                try
                {
                    if (command.Stop)
                        Stop(command.InstanceId);
                    else if (!processes.ContainsKey(command.InstanceId))
                        Launch(command);
                }
                catch (Exception exception)
                {
                    Log.Error(exception, "Could not apply the process command for zone instance {InstanceId}", command.InstanceId);
                }
            }
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Could not reconcile launcher zone instances");
        }
        finally
        {
            try
            {
                if (ownsHost && Environment.TickCount64 - leaseRenewedAt > 80000)
                {
                    Log.Warning("Launcher lease could not be renewed, stopping its zone instances");
                    foreach (var id in processes.Keys.ToArray())
                        Stop(id);
                    ownsHost = false;
                }
            }
            catch (Exception exception)
            {
                Log.Error(exception, "Could not stop zone instances after the launcher lease expired");
            }
            finally { Monitor.Exit(sync); }
        }
    }

    private bool Register()
    {
        using var client = clients.CreateClient("OWSInstanceManagement");
        client.Timeout = TimeSpan.FromSeconds(15);
        using var response = client.PostAsJsonAsync("api/Instance/RegisterLauncher", new
        {
            request = new RegisterInstanceLauncherRequestPayload
            {
                launcherGUID = launcherGuid.ToString("D"),
                ServerIP = options.ServerIP,
                InternalServerIP = options.InternalServerIP,
                MaxNumberOfInstances = options.MaxNumberOfInstances,
                StartingInstancePort = options.StartingInstancePort
            }
        }).GetAwaiter().GetResult();
        var result = response.IsSuccessStatusCode
            ? response.Content.ReadFromJsonAsync<SuccessAndErrorMessage>().GetAwaiter().GetResult() : null;
        if (result?.Success == true)
            return true;
        Log.Warning("Launcher registration failed with {Status}: {Error}", response.StatusCode, result?.ErrorMessage);
        return false;
    }

    private ReconcileLauncherResult Reconcile(bool stopping)
    {
        using var client = clients.CreateClient("OWSInstanceManagement");
        client.Timeout = TimeSpan.FromSeconds(15);
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/Instance/ReconcileLauncher")
        {
            Content = JsonContent.Create(new ReconcileLauncherRequest
            {
                LauncherGuid = launcherGuid,
                RunId = runId,
                Stopping = stopping,
                Zones = stopping ? Array.Empty<LauncherZoneTarget>() : options.Zones.Select(zone => new LauncherZoneTarget(zone.Key, zone.Value.ServerType,
                    zone.Value.MinimumRunningInstances)).ToArray(),
                Processes = processes.Select(process => new LauncherProcessReport(process.Key, process.Value.EdgePlayers)).ToArray()
            })
        };
        request.Headers.Add(ServerCredentials.LauncherHeader, credential);
        using var response = client.SendAsync(request).GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
        {
            Log.Warning("Launcher reconciliation returned {Status}: {Response}", response.StatusCode,
                response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            return null;
        }
        return response.Content.ReadFromJsonAsync<ReconcileLauncherResult>().GetAwaiter().GetResult();
    }

    private void Launch(LauncherInstanceCommand command)
    {
        var port = command.Port.ToString(CultureInfo.InvariantCulture);
        var startInfo = new ProcessStartInfo { UseShellExecute = false };
        var edge = command.EdgeServerId.HasValue;
        if (edge)
        {
            var profile = options.Zones.First(zone => string.Equals(zone.Key, command.ZoneName, StringComparison.OrdinalIgnoreCase)).Value;
            startInfo.FileName = Path.GetFullPath(options.PathToNiluxEdgeServer);
            startInfo.WorkingDirectory = Path.GetDirectoryName(startInfo.FileName);
            startInfo.ArgumentList.Add("--map=" + Path.GetFullPath(profile.EdgeMapConfig));
            startInfo.ArgumentList.Add("--ows-port=" + port);
            startInfo.ArgumentList.Add("--ows-edge-id=" + command.EdgeServerId.Value.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--ows-redemption-url=" + options.NiluxTicketRedemptionUrl);
            startInfo.Environment["NILUX_OWS_EDGE_CREDENTIAL"] = ReconcileLauncherRequest.EdgeCredential(credential, runId, command.InstanceId);
            startInfo.RedirectStandardOutput = true;
        }
        else
        {
            startInfo.FileName = options.PathToDedicatedServer;
            if (options.IsServerEditor)
                startInfo.ArgumentList.Add(options.PathToUProject);
            startInfo.ArgumentList.Add(command.MapName + "?listen");
            startInfo.ArgumentList.Add("-server");
            if (options.UseServerLog)
                startInfo.ArgumentList.Add("-log");
            if (options.UseNoSteam)
                startInfo.ArgumentList.Add("-nosteam");
            startInfo.ArgumentList.Add("-port=" + port);
            startInfo.ArgumentList.Add("-zoneinstanceid=" + command.InstanceId.ToString(CultureInfo.InvariantCulture));
        }
        startInfo.Environment.Remove(ServerCredentials.LauncherVariable);

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("The server process did not start.");
            var child = new Child(process, new ChildIdentity(process.Id, process.StartTime.ToUniversalTime().Ticks));
            processes.Add(command.InstanceId, child);
            SaveChildren();
            if (edge)
            {
                process.OutputDataReceived += (_, data) => child.ReadEdgeOutput(data.Data);
                process.BeginOutputReadLine();
            }
            Log.Information("Started zone {ZoneName} instance {InstanceId} on port {Port} (PID {ProcessId})",
                command.ZoneName, command.InstanceId, command.Port, process.Id);
        }
        catch
        {
            if (processes.ContainsKey(command.InstanceId))
                Stop(command.InstanceId);
            else
                process.Dispose();
            throw;
        }
    }

    private void Stop(int id)
    {
        if (!processes.TryGetValue(id, out var child))
            return;
        StopProcess(child.Process);
        child.Process.Dispose();
        processes.Remove(id);
        SaveChildren();
    }

    private static void StopProcess(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(5000))
                throw new InvalidOperationException("The server process did not stop.");
        }
    }

    public void Dispose()
    {
        timer?.Dispose();
        lock (sync)
        {
            disposed = true;
            try
            {
                foreach (var id in processes.Keys.ToArray())
                {
                    try { Stop(id); }
                    catch (Exception exception) { Log.Error(exception, "Could not stop zone instance {InstanceId}", id); }
                }
                if (ownsHost && processes.Count == 0)
                    Reconcile(stopping: true);
            }
            finally
            {
                launcherLock?.Dispose();
            }
        }
    }

    private sealed record ChildIdentity(int Id, long StartTicks);

    private sealed class Child(Process process, ChildIdentity identity)
    {
        private int edgePlayers = -1;
        private long edgeHeartbeat;
        public Process Process => process;
        public ChildIdentity Identity => identity;

        public int? EdgePlayers
        {
            get
            {
                var count = Volatile.Read(ref edgePlayers);
                return count >= 0 && Environment.TickCount64 - Interlocked.Read(ref edgeHeartbeat) < 15000 ? count : null;
            }
        }

        public void ReadEdgeOutput(string line)
        {
            if (line == null)
                return;
            const string prefix = "OWS_EDGE_PLAYERS=";
            if (line.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(line.AsSpan(prefix.Length), out var count))
            {
                Interlocked.Exchange(ref edgeHeartbeat, Environment.TickCount64);
                Volatile.Write(ref edgePlayers, count);
            }
            else
                Log.Debug("Nilux Edge: {Output}", line);
        }
    }
}
