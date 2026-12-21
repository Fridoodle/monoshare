using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Monoshare;

// A share owns one Notification Center entry. Windows draws the banner and
// handles scaling, theme, dismissal and Do Not Disturb.
internal sealed class Notification
{
    internal const string AppId = "Fridoodle.MonoShare";
    static ToastNotifier? notifier;
    readonly string tag = Guid.NewGuid().ToString("N")[..16];
    ToastNotification? current;

    static ToastNotifier Register()
    {
        // Unpackaged desktop apps need a per-user identity, including portable installs.
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId);
        key.SetValue("DisplayName", "MonoShare");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "monoshare");
        Directory.CreateDirectory(folder);
        var icon = Path.Combine(folder, "notification.png");
        if (!File.Exists(icon))
        {
            // The high resolution frames of the bundled ICO are already PNGs.
            using var stream = typeof(Notification).Assembly.GetManifestResourceStream("monoshare.ico")!;
            using var reader = new BinaryReader(stream);
            stream.Position = 4;
            int count = reader.ReadUInt16();
            stream.Position = 6 + (count - 1) * 16 + 8;
            int length = reader.ReadInt32();
            stream.Position = reader.ReadInt32();
            File.WriteAllBytes(icon, reader.ReadBytes(length));
        }
        key.SetValue("IconUri", icon);
        key.SetValue("IconBackgroundColor", "0");
        return ToastNotificationManager.CreateToastNotifier(AppId);
    }

    internal static XmlDocument Content(string title, string text, string? button)
    {
        var doc = new XmlDocument();
        static string Escape(string value) => System.Security.SecurityElement.Escape(value);
        string actions = button == null ? "" :
            $"<actions><action content='{Escape(button)}' arguments='invoke'/></actions><audio silent='true'/>";
        doc.LoadXml($"<toast><visual><binding template='ToastGeneric'><text>{Escape(title)}</text>" +
            $"<text>{Escape(text)}</text></binding></visual>{actions}</toast>");
        return doc;
    }

    public void Show(string title, string text, bool error = false, string? button = null, Action? click = null)
    {
        current = null;
        try
        {
            notifier ??= Register();
            var toast = new ToastNotification(Content(title, text, button))
            {
                Tag = tag,
                ExpirationTime = DateTimeOffset.Now.AddMinutes(error || click != null ? 10 : 2)
            };
            if (click != null)
            {
                current = toast;
                toast.Activated += (_, args) =>
                {
                    if (args is ToastActivatedEventArgs { Arguments: "invoke" })
                        Host.Post(() => { if (current == toast) click(); });
                };
            }
            toast.Failed += (_, args) => Sharer.Log($"Windows notification failed: {args.ErrorCode.Message}");
            notifier.Show(toast);
        }
        catch (Exception e)
        {
            // A disabled or unavailable notification service must never stop a share.
            notifier = null;
            Sharer.Log($"Could not show Windows notification: {e}");
        }
    }
}
