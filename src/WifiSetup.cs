using System;
using System.Xml;

namespace NetworkRecovery
{
    internal interface IWifiProfiles
    {
        string Read(string name, out uint flags);
        void Write(string xml, bool overwrite);
        void Remove(string name);
    }

    internal static class WifiSetup
    {
        // Called inside the action lease. Keep the Windows-protected original only
        // in memory until connection verification AND task installation succeed.
        internal static void Apply(IWifiProfiles profiles, WifiNetwork network, string password, Action<string> activate)
        {
            if (network == null) throw new ArgumentNullException("network");
            if (activate == null) throw new ArgumentNullException("activate");
            bool existing = network.HasSavedProfile;
            string name = existing ? network.ProfileName : "NetworkRecovery-" + network.SsidHex;
            string previous = null, update = null;
            uint flags;
            if (existing)
            {
                if (String.IsNullOrEmpty(name)) throw new InvalidOperationException("請重新掃描已儲存的 Wi-Fi 設定。");
                previous = profiles.Read(name, out flags);
                if ((flags & 2) != 0) throw new InvalidOperationException("此 Wi-Fi 設定只供目前使用者使用，開機背景服務無法使用。請在 Windows 將它設為所有使用者可用，或以管理員重新建立 Wi-Fi 連線，再重試。");
                if (!String.IsNullOrEmpty(password))
                {
                    if ((flags & 1) != 0) throw new InvalidOperationException("此 Wi-Fi 由公司原則管理，無法在此修改密碼。");
                    if (!network.IsSupportedPersonal) throw new InvalidOperationException("只有 WPA2／WPA3 個人網絡能在此更新密碼；企業 Wi-Fi 請在 Windows 修改。");
                    update = NetworkManager.BuildNewProfileXml(network, password, name);
                }
                else
                {
                    XmlDocument doc = new XmlDocument { XmlResolver = null };
                    doc.LoadXml(previous);
                    XmlNamespaceManager ns = new XmlNamespaceManager(doc.NameTable);
                    ns.AddNamespace("w", "http://www.microsoft.com/networking/WLAN/profile/v1");
                    XmlNode mode = doc.SelectSingleNode("/w:WLANProfile/w:connectionMode", ns);
                    if (mode == null) throw new InvalidOperationException("已存 Wi-Fi 設定缺少 connectionMode，請先在 Windows 啟用自動連線。");
                    if (mode.InnerText != "auto")
                    {
                        if ((flags & 1) != 0) throw new InvalidOperationException("此 Wi-Fi 由公司原則管理，請由管理員啟用自動連線。");
                        mode.InnerText = "auto";
                        update = doc.OuterXml;
                    }
                }
            }
            else update = NetworkManager.BuildNewProfileXml(network, password, name);

            if (update == null) { activate(name); return; }
            // A rejected write (including a same-name collision) never owns a rollback.
            profiles.Write(update, existing);
            string applied = null;
            try
            {
                applied = profiles.Read(name, out flags);
                activate(name);
            }
            catch (Exception failure)
            {
                try
                {
                    // A user or another app may have edited the profile while we waited.
                    if (String.IsNullOrEmpty(applied) || profiles.Read(name, out flags) != applied || (flags & 3) != 0)
                        throw new InvalidOperationException();
                    if (existing) profiles.Write(previous, true);
                    else profiles.Remove(name);
                }
                catch
                {
                    throw new InvalidOperationException(failure.Message + " Wi-Fi 設定未能安全還原，請在 Windows 檢查連線設定。", failure);
                }
                throw new InvalidOperationException(failure.Message +
                    (existing ? " 已還原原有 Wi-Fi 設定。" : " 已移除此操作新建的 Wi-Fi 設定。"), failure);
            }
        }
    }
}
