using System;
using System.Runtime.InteropServices;
using NetworkRecovery;

internal sealed class WifiSetupChecks : IWifiProfiles
{
    private const string Auto = "<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\"><connectionMode>auto</connectionMode></WLANProfile>";
    private static int passed;
    private string current;
    private uint access;
    private int writes, removals;
    private bool failRestore;

    public string Read(string name, out uint flags)
    {
        flags = access;
        return current;
    }
    public void Write(string xml, bool overwrite)
    {
        if (!overwrite && current != null) throw new InvalidOperationException("collision");
        if (failRestore && writes > 0) throw new InvalidOperationException("simulated failure");
        writes++;
        // The fake store never retains the supplied key.
        current = xml.Contains("<keyMaterial>") ? "protected replacement" : xml;
    }
    public void Remove(string name) { removals++; current = null; }

    private static void Check(bool ok, string message)
    { if (!ok) throw new Exception(message); passed++; }
    private static string Failure(Action action)
    {
        try { action(); }
        catch (InvalidOperationException ex) { return ex.Message; }
        throw new Exception("expected setup failure");
    }
    private static void CheckNotifications()
    {
        var result = new NetworkManager.ConnectionResult { Profile = "primary", Ssid = new byte[36] };
        int size = Marshal.SizeOf(result);
        Check(size == 564, "WLAN connection notification prefix layout");
        IntPtr data = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(result, data, false);
            var adapter = Guid.NewGuid();
            var n = new NetworkManager.WlanNotification { Source = 8, Code = 10, Adapter = adapter, Size = (uint)size, Data = data };
            Check(NetworkManager.ConnectionOutcome(n, adapter, "primary") == true, "new success for selected adapter and profile");
            Check(NetworkManager.ConnectionOutcome(n, adapter, "other") == null, "ignore other profiles");
            Check(NetworkManager.ConnectionOutcome(n, Guid.NewGuid(), "primary") == null, "ignore other adapters");
            n.Code = 9;
            Check(NetworkManager.ConnectionOutcome(n, adapter, "primary") == null, "connection start is not completion");
            n.Code = 10; n.Size--;
            Check(NetworkManager.ConnectionOutcome(n, adapter, "primary") == null, "ignore truncated notifications");
            n.Size++; result.Reason = 1; Marshal.StructureToPtr(result, data, true);
            Check(NetworkManager.ConnectionOutcome(n, adapter, "primary") == false, "failed association rejects the change");
        }
        finally { Marshal.DestroyStructure(data, typeof(NetworkManager.ConnectionResult)); Marshal.FreeHGlobal(data); }
    }

    internal static void Run()
    {
        var saved = new WifiNetwork { HasSavedProfile = true, ProfileName = "primary", SsidHex = "41", Auth = 7, Cipher = 4, IsSupportedPersonal = true };
        var fresh = new WifiNetwork { SsidHex = "42", Auth = 7, Cipher = 4, IsSupportedPersonal = true };
        var edit = new string('x', 8);
        Check(saved.NeedsPassword(true) && !saved.NeedsPassword(false) && fresh.NeedsPassword(false), "password requirement is independent of visibility");
        var store = new WifiSetupChecks { current = Auto };
        bool activated = false;
        WifiSetup.Apply(store, saved, edit, delegate(string name) { activated = name == "primary"; });
        Check(activated && store.writes == 1 && store.removals == 0 && store.current != Auto, "successful installation commits the update");
        Action<string> reject = delegate { throw new InvalidOperationException("simulated verification or installation failure"); };
        store = new WifiSetupChecks { current = Auto };
        string message = Failure(delegate { WifiSetup.Apply(store, saved, edit, reject); });
        Check(!message.Contains(edit) && store.current == Auto && store.writes == 2 && store.removals == 0, "failed update restores existing profile");
        store = new WifiSetupChecks { current = Auto };
        Failure(delegate { WifiSetup.Apply(store, saved, "", reject); });
        Check(store.writes == 0 && store.removals == 0, "unchanged profile is never rewritten");
        string manual = Auto.Replace(">auto<", ">manual<");
        store = new WifiSetupChecks { current = manual };
        Failure(delegate { WifiSetup.Apply(store, saved, "", reject); });
        Check(store.writes == 2 && store.current == manual, "manual mode restored if installation fails");
        store = new WifiSetupChecks();
        Failure(delegate { WifiSetup.Apply(store, fresh, edit, reject); });
        Check(store.current == null && store.writes == 1 && store.removals == 1, "only the newly created profile is removed");
        store = new WifiSetupChecks { current = Auto };
        Failure(delegate { WifiSetup.Apply(store, fresh, edit, reject); });
        Check(store.current == Auto && store.writes == 0 && store.removals == 0, "existing same-name profile preserved on collision");
        store = new WifiSetupChecks { current = Auto, failRestore = true };
        message = Failure(delegate { WifiSetup.Apply(store, saved, edit, reject); });
        Check(message.Contains("未能安全還原") && !message.Contains(edit), "rollback failure reported without secret");
        store = new WifiSetupChecks();
        Failure(delegate { WifiSetup.Apply(store, fresh, edit, delegate(string name) { store.current = "other"; reject(name); }); });
        Check(store.current == "other" && store.removals == 0, "external change not deleted");
        foreach (uint flags in new uint[] { 1, 2 })
        {
            store = new WifiSetupChecks { current = Auto, access = flags };
            Failure(delegate { WifiSetup.Apply(store, saved, edit, reject); });
            Check(store.writes == 0 && store.removals == 0, "group and per-user profile restrictions still apply");
        }
        CheckNotifications();
        Console.WriteLine("PASS: " + passed + " Wi-Fi setup and notification checks using fake profiles and memory only.");
    }
}
