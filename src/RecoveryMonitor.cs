using System;
using System.Collections.Generic;

namespace NetworkRecovery
{
    // The engine holds the cross-process action lease for each tick. Tests supply
    // a monotonic clock and simulated actions and never start the Windows monitor.
    internal interface IRecoveryActions
    {
        double Seconds { get; }
        RestartBudget LoadBudget();
        bool SaveBudget(RestartBudget budget);
        bool InternetAvailable();
        List<WifiNetwork> Scan(bool finalCheck);
        string ReadPrimarySsid();
        void Connect(string profile);
        void RestartAdapter();
        void WriteRestartReason(string reason);
        int Shutdown();
        void Publish(string state, bool online);
        void Log(string message);
    }

    internal sealed class RecoveryMonitor
    {
        private readonly AppConfig config;
        private readonly IRecoveryActions actions;
        private readonly double graceEnd;
        private RestartBudget budget;
        private bool dirty, startupInterrupted, targetAbsent;
        private double? failureSince, repairedAt;
        private double nextScan;
        private int candidateIndex;
        private string observationRevision, target;

        internal RecoveryMonitor(AppConfig config, IRecoveryActions actions)
        {
            this.config = config;
            this.actions = actions;
            target = config.WifiSsidHex;
            graceEnd = StartupPolicy.GraceDeadline(actions.Seconds, config.StartupGraceSeconds);
        }

        internal void Tick(bool online, PauseState pause, bool paused)
        {
            bool first = budget == null;
            // The single monitor owns this history. Revalidate before a possible
            // reboot, but never replace a pending reset with the stale snapshot.
            bool due = repairedAt.HasValue && actions.Seconds - repairedAt.Value >= config.RepairSeconds;
            if (first || (due && !dirty))
            {
                budget = actions.LoadBudget();
                dirty = first || budget.IsFallback;
                // Corruption also lost the last processed resume marker. Establish
                // a baseline before saving the five conservative reservations.
                if (budget.IsFallback && !paused) budget.ResumeRevision = pause.Revision ?? "";
            }

            // A manual repair recorded before this monitor started is not a new event.
            if (!first && !String.IsNullOrEmpty(pause.ObservationRevision) &&
                observationRevision != pause.ObservationRevision) ResetObservation();
            observationRevision = pause.ObservationRevision;
            if (!paused && budget.TryResume(pause.Revision))
            {
                dirty = true;
                if (!first) ResetObservation();
            }
            if (online) ObserveInternet();
            else PersistChanges();

            if (paused)
            {
                ResetObservation();
                actions.Publish("已暫停", online);
                return;
            }
            if (online) { actions.Publish("正常", true); return; }

            double now = actions.Seconds;
            bool restartDue = repairedAt.HasValue && now - repairedAt.Value >= config.RepairSeconds;
            if (config.ReconnectWifi && now >= graceEnd && (restartDue || now >= nextScan))
                ScanAndRetry(restartDue);
            if (targetAbsent)
            {
                failureSince = repairedAt = null;
                startupInterrupted = true;
                actions.Publish("等待目標 Wi-Fi（持續掃描）", false);
                return;
            }

            now = actions.Seconds;
            if (!failureSince.HasValue) failureSince = now;
            if (!repairedAt.HasValue && StartupPolicy.ShouldRepair(now, failureSince.Value,
                graceEnd, startupInterrupted, config.OfflineSeconds))
            {
                actions.Publish("修復中", false);
                try
                {
                    actions.RestartAdapter();
                    if (config.ReconnectWifi && !String.IsNullOrWhiteSpace(config.WifiProfileName))
                        actions.Connect(config.WifiProfileName);
                }
                catch (Exception ex) { actions.Log("Adapter repair failed: " + ex.GetType().Name); }
                repairedAt = actions.Seconds;
            }
            else if (restartDue && repairedAt.HasValue)
            {
                if (actions.InternetAvailable())
                {
                    ObserveInternet();
                    actions.Publish("正常", true);
                    return;
                }
                if (!dirty) RequestRestart();
                ResetObservation();
                failureSince = actions.Seconds;
            }
            else actions.Publish(repairedAt.HasValue ? "修復後觀察中" : "無外網，等待修復", false);
        }

        private void ResetObservation()
        {
            // No event shortens the boot grace period. After an interruption the
            // ordinary offline interval also has to elapse.
            startupInterrupted = true;
            failureSince = repairedAt = null;
            nextScan = 0;
            targetAbsent = false;
            candidateIndex = 0;
        }

        private void ObserveInternet()
        {
            if (failureSince.HasValue) actions.Log("Internet connection restored; recovery cancelled.");
            ResetObservation();
            if (budget.HasHistory) { budget.ObserveInternet(true); dirty = true; }
            PersistChanges();
        }

        private void PersistChanges()
        {
            if (dirty) dirty = !actions.SaveBudget(budget);
        }

        private void ScanAndRetry(bool finalCheck)
        {
            bool previousAbsent = targetAbsent;
            targetAbsent = false;
            try
            {
                List<WifiNetwork> networks = actions.Scan(finalCheck);
                if (String.IsNullOrEmpty(target))
                {
                    try { target = actions.ReadPrimarySsid(); }
                    catch (Exception ex) { actions.Log("Primary profile identity unavailable: " + ex.GetType().Name); }
                }
                targetAbsent = WifiRecoveryPolicy.TargetAbsent(networks, target, config.WifiProfileName);
                if (previousAbsent && !targetAbsent) ResetObservation();
                // Do not initiate another connection just before the last Internet probe.
                if (!finalCheck || targetAbsent)
                {
                    List<string> candidates = WifiRecoveryPolicy.Candidates(networks, config.WifiProfileName);
                    if (candidates.Count > 0) actions.Connect(candidates[candidateIndex++ % candidates.Count]);
                }
            }
            catch (Exception ex)
            {
                // A rejected connection must not erase a successful absent-target scan.
                actions.Log("Wi-Fi scan/reconnect failed: " + ex.GetType().Name);
            }
            nextScan = actions.Seconds + 30;
        }

        private void RequestRestart()
        {
            try
            {
                RestartRequest.Execute(delegate {
                    if (budget.TryReserve(actions.Seconds)) return true;
                    actions.Log("已達 4 小時重啟上限，改為修復網卡。"); return false;
                }, delegate { return actions.SaveBudget(budget); },
                delegate { actions.WriteRestartReason("修復後 " + config.RepairSeconds + " 秒仍無外網"); },
                delegate {
                    int result = actions.Shutdown();
                    if (result != 0) actions.Log("Windows restart request failed, exit=" + result + ".");
                    return result;
                });
            }
            catch (Exception ex) { actions.Log("Restart deferred: " + ex.GetType().Name); }
        }
    }
}
