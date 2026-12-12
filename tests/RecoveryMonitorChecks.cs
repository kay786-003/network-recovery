using System;
using System.Collections.Generic;
using System.IO;
using NetworkRecovery;

// Exercise consecutive production ticks. This fixture has no Windows, network,
// process, scheduler or real clock dependencies.
internal sealed class RecoveryMonitorChecks : IRecoveryActions
{
    private static int passed;
    private static readonly DateTime Epoch = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly AppConfig config = new AppConfig();
    private PauseState control = new PauseState();
    private RestartHistory history;
    private RecoveryMonitor monitor;
    private bool corrupt, failSave, failLog, recheck, absent, empty, rejectConnect;
    private int repairs, reboots, probes, scans, finalScans, reasons, reads;
    private string status, lastProfile;
    public double Seconds { get; private set; }

    private RecoveryMonitorChecks(bool wifi = false)
    {
        Seconds = 20;
        config.ReconnectWifi = wifi;
        config.WifiProfileName = "primary";
        monitor = new RecoveryMonitor(config, this);
    }
    private void Full(string revision)
    {
        RestartBudget budget = RestartBudget.Blocked(0);
        budget.ResumeRevision = revision;
        SaveBudget(budget);
    }
    private void Tick(double now, bool online = false)
    {
        Seconds = now;
        monitor.Tick(online, control, control.Remaining("boot", now, Epoch.AddSeconds(now)) > 0);
    }
    public RestartBudget LoadBudget()
    {
        reads++;
        return corrupt ? RestartBudget.Blocked(Seconds) :
            new RestartBudget(history, "boot", Seconds, Epoch.AddSeconds(Seconds));
    }
    public bool SaveBudget(RestartBudget budget)
    {
        if (failSave) return false;
        history = budget.Snapshot("boot", Seconds, Epoch.AddSeconds(Seconds));
        corrupt = false;
        return true;
    }
    public bool InternetAvailable() { probes++; return recheck; }
    public List<WifiNetwork> Scan(bool finalCheck)
    {
        scans++;
        if (finalCheck) finalScans++;
        var networks = new List<WifiNetwork>();
        if (empty) return networks;
        if (!absent) networks.Add(new WifiNetwork { ProfileName = "primary", SsidHex = "41",
            IsVisible = true, IsConnectable = true, HasSavedProfile = true });
        networks.Add(new WifiNetwork { ProfileName = "alternative", SsidHex = "42",
            IsVisible = true, IsConnectable = true, HasSavedProfile = true });
        return networks;
    }
    public string ReadPrimarySsid() { return "41"; }
    public void Connect(string profile) { lastProfile = profile; if (rejectConnect) throw new IOException(); }
    public void RestartAdapter() { repairs++; }
    public void WriteRestartReason(string reason)
    {
        if (failLog) throw new IOException();
        if (history.Ages.Count == 0 || String.IsNullOrEmpty(reason)) throw new Exception("missing reservation or reason");
        reasons++;
    }
    public int Shutdown() { reboots++; return 0; }
    public void Publish(string state, bool online) { status = state; }
    public void Log(string message) { }

    private static void Check(bool value, string message)
    { if (!value) throw new Exception(message); passed++; }

    private static void Startup()
    {
        var f = new RecoveryMonitorChecks(true);
        f.control.ObservationRevision = "repair-from-previous-boot";
        f.Tick(20); f.Tick(200); f.Tick(260); f.Tick(299.99);
        Check(f.scans == 0 && f.repairs == 0 && f.reboots == 0, "old manual repair cannot shorten startup grace");
        f.Tick(300);
        Check(f.repairs == 1, "continuous outage repairs at 300");
        f.Tick(359.99);
        Check(f.reboots == 0, "no reboot before 60 seconds");
        f.Tick(360);
        Check(f.reboots == 1 && f.reasons == 1 && f.history.Ages.Count == 1, "restart after the full repair interval");
        f = new RecoveryMonitorChecks();
        f.Tick(20); f.control.ObservationRevision = "recent"; f.Tick(280); f.Tick(300); f.Tick(459.99);
        Check(f.repairs == 0, "new manual repair restarts observation");
        f.Tick(460);
        Check(f.repairs == 1, "ordinary interval after manual repair");
        f = new RecoveryMonitorChecks(true);
        f.Tick(20); f.control.Revision = "cancel"; f.Tick(30); f.Tick(250);
        Check(f.scans == 0 && f.repairs == 0, "even a real resume cannot remove startup grace");
        f.Tick(300);
        Check(f.repairs == 1, "resume keeps the 300-second minimum");
    }

    private static void BudgetAndControl()
    {
        var f = new RecoveryMonitorChecks { corrupt = true };
        f.control.Revision = "already-cancelled";
        f.Tick(20);
        Check(f.history.Ages.Count == 5 && f.history.ResumeRevision == f.control.Revision, "baseline old revision before saving blocked history");
        f.monitor = new RecoveryMonitor(f.config, f);
        f.Tick(25); f.Tick(300); f.Tick(360);
        Check(f.reboots == 0 && f.history.Ages.Count == 5, "corruption plus prior cancellation blocks a sixth reboot");
        f.Tick(540);
        Check(f.repairs == 2, "full budget still repairs");
        f.Tick(600, true);
        Check(f.history.Ages.Count == 0, "real Internet response clears the fallback");
        f = new RecoveryMonitorChecks();
        f.control.Revision = "previous";
        f.Tick(20); f.Tick(300); f.corrupt = true; f.Tick(360);
        Check(f.history.Ages.Count == 5 && f.reboots == 0, "history corrupted during observation is rechecked before requesting restart");
        f = new RecoveryMonitorChecks();
        f.Full("old");
        f.Tick(20); f.Tick(300); f.Tick(360);
        Check(f.reboots == 0 && f.history.Ages.Count == 5 && f.history.ResumeRevision == "old", "missing control cannot grant a new window");
        f.control.Revision = "old"; f.Tick(365);
        Check(f.history.Ages.Count == 5, "restored control cannot replay an old cancellation");
        f.control.Revision = "new"; f.Tick(370);
        Check(f.history.Ages.Count == 0 && f.history.ResumeRevision == "new", "new cancel observed between ticks resets once");
        f.Tick(550); f.Tick(610); f.Tick(615);
        Check(f.reboots == 1 && f.history.Ages.Count == 1, "cancel not applied twice");
        f = new RecoveryMonitorChecks();
        f.Full("old");
        f.control = new PauseState { Revision = "pause", Hours = 1, Started = 10, StartedUtc = Epoch.AddSeconds(10), BootId = "boot" };
        f.Tick(20); f.Tick(3609);
        Check(f.history.Ages.Count == 5 && f.repairs == 0, "active pause defers repair and reset");
        f.Tick(3610); f.Tick(3789);
        Check(f.history.Ages.Count == 0 && f.repairs == 0, "expiry clears once and starts new observation");
        f.Tick(3790);
        Check(f.repairs == 1, "expiry waits the full offline interval");
    }

    private static void InternetAndDurability()
    {
        foreach (bool lastProbe in new[] { false, true })
        {
            var f = new RecoveryMonitorChecks();
            f.Full(""); f.Tick(20); f.Tick(300);
            f.recheck = lastProbe; f.Tick(360, !lastProbe);
            Check(f.probes == (lastProbe ? 1 : 0) && f.status == "正常" && f.history.Ages.Count == 0,
                "both Internet success paths persist immediately and publish normal");
            f.recheck = false; f.Tick(365); f.Tick(545); f.Tick(605);
            Check(f.reboots == 1 && f.history.Ages.Count == 1, "new outage has a fresh window");
        }
        var retry = new RecoveryMonitorChecks();
        retry.Full(""); retry.Tick(20); retry.Tick(300); retry.recheck = true; retry.failSave = true; retry.Tick(360);
        int previousReads = retry.reads;
        retry.Tick(365); retry.failSave = false; retry.Tick(370);
        Check(retry.reads == previousReads && retry.history.Ages.Count == 0, "failed reset save retries without reloading stale data");
        var blocked = new RecoveryMonitorChecks();
        blocked.Tick(20); blocked.Tick(300); blocked.failSave = true; blocked.Tick(360);
        Check(blocked.reboots == 0 && blocked.reasons == 0, "failed reservation blocks restart");
        blocked.failSave = false; blocked.failLog = true; blocked.Tick(540); blocked.Tick(600);
        Check(blocked.reboots == 0 && blocked.history.Ages.Count == 1, "failed reason blocks restart and retains reservation");
    }

    private static void Wifi()
    {
        var f = new RecoveryMonitorChecks(true);
        f.Tick(20); f.Tick(300); f.Tick(355);
        f.absent = true; f.rejectConnect = true; f.Tick(360);
        Check(f.finalScans == 1 && f.probes == 0 && f.reboots == 0 && f.history.Ages.Count == 0,
            "target disappearing after a recent scan prevents restart");
        Check(f.lastProfile == "alternative" && f.status.Contains("Wi-Fi"), "rejected fallback cannot undo a successful absent scan");
        f.absent = false; f.rejectConnect = false; f.Tick(390);
        Check(f.lastProfile == "primary" && f.repairs == 1, "target return prioritizes primary and restarts observation");
        f.Tick(570);
        Check(f.repairs == 2, "retry after full interval");
        f.empty = true; f.Tick(630);
        Check(f.finalScans == 2 && f.reboots == 1 && f.probes == 1, "no visible SSIDs still takes normal restart path");
    }

    public static void Main()
    {
        var report = new MonitorStatus { State = "steady", Online = true, BootId = "boot", Updated = 100 };
        Check(!report.NeedsUpdate("steady", true, "boot", 129.99) && report.NeedsUpdate("steady", true, "boot", 130),
            "unchanged report is refreshed at 30 seconds");
        Check(report.NeedsUpdate("changed", true, "boot", 101) && report.NeedsUpdate("steady", false, "boot", 101)
            && report.NeedsUpdate("steady", true, "other", 101), "state, link or boot changes publish immediately");
        Startup(); BudgetAndControl(); InternetAndDurability(); Wifi();
        Console.WriteLine("PASS: " + passed + " simulated monitor-loop checks. All network, clock, state and reboot operations are fake.");
    }
}
