using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;
using Deceive.Properties;

namespace Deceive;

internal class MainController : ApplicationContext
{
    internal MainController()
    {
        TrayIcon = new NotifyIcon
        {
            Icon = Resources.DeceiveIcon,
            Visible = true,
            BalloonTipTitle = StartupHandler.DeceiveTitle,
            BalloonTipText = "Deceive is currently masking your status. Right-click the tray icon for more options."
        };
        TrayIcon.ShowBalloonTip(5000);

        LoadStatus();
        UpdateTray();
    }

    private NotifyIcon TrayIcon { get; }
    public bool Enabled { get; set; } = true;
    public string Status { get; set; } = null!;
    private string StatusFile { get; } = Path.Combine(Persistence.DataDir, "status");
    public bool ConnectToMuc { get; set; } = true;

    // Friends (Riot IDs) who still see your real status. Replaced as a whole on change, so readers on other threads get a stable list.
    public IReadOnlyList<string> AllowedFriends { get; private set; } = Persistence.GetAllowedFriends();
    private bool SentIntroductionText { get; set; } = false;
    private CancellationTokenSource? ShutdownToken { get; set; } = null;

    private ToolStripMenuItem EnabledMenuItem { get; set; } = null!;
    private ToolStripMenuItem ChatStatus { get; set; } = null!;
    private ToolStripMenuItem OfflineStatus { get; set; } = null!;
    private ToolStripMenuItem MobileStatus { get; set; } = null!;

    private List<ProxiedConnection> Connections { get; } = new();

    public void StartServingClients(TcpListener server, X509Certificate2 serverCert, string chatHost, int chatPort)
    {
        Task.Run(() => ServeClientsAsync(server, serverCert, chatHost, chatPort));
    }

    private async Task ServeClientsAsync(TcpListener server, X509Certificate2 serverCert, string chatHost, int chatPort)
    {
        while (true)
        {
            try
            {
                // no need to shutdown, we received a new request
                ShutdownToken?.Cancel();
                ShutdownToken = null;

                var incoming = await server.AcceptTcpClientAsync();
                var sslIncoming = new SslStream(incoming.GetStream());
                await sslIncoming.AuthenticateAsServerAsync(serverCert);

                TcpClient outgoing;
                while (true)
                {
                    try
                    {
                        outgoing = new TcpClient(chatHost, chatPort);
                        break;
                    }
                    catch (SocketException e)
                    {
                        Trace.WriteLine(e);
                        var result = MessageBox.Show(
                            "Unable to connect to the chat server. Please check your internet connection. " +
                            "If this issue persists and you can connect to chat normally without Deceive, " +
                            "please file a bug report through GitHub (https://github.com/molenzwiebel/Deceive) or Discord.",
                            StartupHandler.DeceiveTitle,
                            MessageBoxButtons.RetryCancel,
                            MessageBoxIcon.Error,
                            MessageBoxDefaultButton.Button1
                        );
                        if (result == DialogResult.Cancel)
                            Environment.Exit(0);
                    }
                }

                var sslOutgoing = new SslStream(outgoing.GetStream());
                await sslOutgoing.AuthenticateAsClientAsync(chatHost);

                var proxiedConnection = new ProxiedConnection(this, sslIncoming, sslOutgoing);
                proxiedConnection.Start();
                proxiedConnection.ConnectionErrored += (_, _) =>
                {
                    Trace.WriteLine("Disconnected incoming connection.");
                    Connections.Remove(proxiedConnection);

                    if (Connections.Count == 0)
                    {
                        Task.Run(ShutdownIfNoReconnect);
                    }
                };
                Connections.Add(proxiedConnection);

                if (!SentIntroductionText && !Persistence.GetHasShownIntroduction())
                {
                    SentIntroductionText = true;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(10_000);
                        await SendIntroductionTextAsync();
                    });
                }
            } catch (Exception e)
            {
                Trace.WriteLine("Failed to handle incoming connection.");
                Trace.WriteLine(e);
            }
        }
    }

    private void UpdateTray()
    {
        var aboutMenuItem = new ToolStripMenuItem(StartupHandler.DeceiveTitle) { Enabled = false };

        EnabledMenuItem = new ToolStripMenuItem("Enabled", null, async (_, _) =>
        {
            Enabled = !Enabled;
            await UpdateStatusAsync(Enabled ? Status : "chat");
            await SendMessageFromFakePlayerAsync(Enabled ? "Deceive is now enabled." : "Deceive is now disabled.");
            UpdateTray();
        })
        { Checked = Enabled };

        var mucMenuItem = new ToolStripMenuItem("Enable lobby chat", null, (_, _) =>
        {
            ConnectToMuc = !ConnectToMuc;
            UpdateTray();
        })
        { Checked = ConnectToMuc };

        ChatStatus = new ToolStripMenuItem("Online", null, async (_, _) =>
        {
            await UpdateStatusAsync(Status = "chat");
            Enabled = true;
            UpdateTray();
        })
        { Checked = Status.Equals("chat") };

        OfflineStatus = new ToolStripMenuItem("Offline", null, async (_, _) =>
        {
            await UpdateStatusAsync(Status = "offline");
            Enabled = true;
            UpdateTray();
        })
        { Checked = Status.Equals("offline") };

        MobileStatus = new ToolStripMenuItem("Mobile", null, async (_, _) =>
        {
            await UpdateStatusAsync(Status = "mobile");
            Enabled = true;
            UpdateTray();
        })
        { Checked = Status.Equals("mobile") };

        var typeMenuItem = new ToolStripMenuItem("Status Type", null, ChatStatus, OfflineStatus, MobileStatus);
        
        var currentStartup = Persistence.GetStartupStatus();
        var startupOnline = new ToolStripMenuItem("Online", null, (_, _) =>
        {
            Persistence.SetStartupStatus("chat");
            UpdateTray();
        })
        { Checked = currentStartup == "chat" };

        var startupOffline = new ToolStripMenuItem("Offline", null, (_, _) =>
        {
            Persistence.SetStartupStatus("offline");
            UpdateTray();
        })
        { Checked = currentStartup == "offline" };

        var startupMobile = new ToolStripMenuItem("Mobile", null, (_, _) =>
        {
            Persistence.SetStartupStatus("mobile");
            UpdateTray();
        })
        { Checked = currentStartup == "mobile" };

        var startupLast = new ToolStripMenuItem("Remember Last", null, (_, _) =>
        {
            Persistence.SetStartupStatus("last");
            UpdateTray();
        })
        { Checked = currentStartup == "last" };

        var startupStatusMenuItem = new ToolStripMenuItem("Default Status on Startup", null, startupOnline, startupOffline, startupMobile, startupLast);

        var allowedFriendsMenuItem = new ToolStripMenuItem("Friends Who See You Online");
        allowedFriendsMenuItem.DropDownItems.Add(new ToolStripMenuItem("Choose Friends...", null, async (_, _) => await ChooseFriendsAsync()));
        if (AllowedFriends.Count > 0)
            allowedFriendsMenuItem.DropDownItems.Add(new ToolStripSeparator());
        foreach (var riotId in AllowedFriends)
        {
            allowedFriendsMenuItem.DropDownItems.Add(new ToolStripMenuItem(riotId + " (click to remove)", null, async (_, _) =>
            {
                await RemoveAllowedFriendAsync(riotId);
            }));
        }

        var restartWithDifferentGameItem = new ToolStripMenuItem("Restart and launch a different game", null, (_, _) =>
        {
            var result = MessageBox.Show(
                "Restart Deceive to launch a different game? This will also stop related games if they are running.",
                StartupHandler.DeceiveTitle,
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1
            );

            if (result is not DialogResult.OK)
                return;

            Utils.KillProcesses();
            Thread.Sleep(2000);

            Persistence.SetDefaultLaunchGame(LaunchGame.Prompt);
            Process.Start(Application.ExecutablePath);
            Environment.Exit(0);
        });

        var quitMenuItem = new ToolStripMenuItem("Quit", null, (_, _) =>
        {
            var result = MessageBox.Show(
                "Are you sure you want to stop Deceive? This will also stop related games if they are running.",
                StartupHandler.DeceiveTitle,
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1
            );

            if (result is not DialogResult.OK)
                return;

            Utils.KillProcesses();
            SaveStatus();
            Application.Exit();
        });

        TrayIcon.ContextMenuStrip = new ContextMenuStrip();

#if DEBUG
        var sendTestMsg = new ToolStripMenuItem("Send message", null, async (_, _) => { await SendMessageFromFakePlayerAsync("Test"); });

        TrayIcon.ContextMenuStrip.Items.AddRange(new ToolStripItem[]
        {
            aboutMenuItem, EnabledMenuItem, typeMenuItem, startupStatusMenuItem, allowedFriendsMenuItem, mucMenuItem, sendTestMsg, restartWithDifferentGameItem, quitMenuItem
        });
#else
        TrayIcon.ContextMenuStrip.Items.AddRange(new ToolStripItem[] { aboutMenuItem, EnabledMenuItem, typeMenuItem, startupStatusMenuItem, allowedFriendsMenuItem, mucMenuItem, restartWithDifferentGameItem, quitMenuItem });
#endif
    }

    public async Task HandleChatMessage(string content)
    {
        var bodyMatch = Regex.Match(content, "<body>(.*?)</body>", RegexOptions.Singleline);
        var body = bodyMatch.Success ? WebUtility.HtmlDecode(bodyMatch.Groups[1].Value).Trim() : string.Empty;

        // Handled first, since a Riot ID could contain words like "online".
        if (body.Equals("allowed", StringComparison.OrdinalIgnoreCase))
        {
            await SendMessageFromFakePlayerAsync(AllowedFriends.Count == 0
                ? "No friends can see your real status. Send \"allow Name#TAG\" to add one."
                : "These friends see your real status: " + string.Join(", ", AllowedFriends));
            return;
        }

        if (body.StartsWith("allow ", StringComparison.OrdinalIgnoreCase))
        {
            await AddAllowedFriendAsync(body.Substring("allow ".Length).Trim());
            return;
        }

        if (body.StartsWith("deny ", StringComparison.OrdinalIgnoreCase))
        {
            var riotId = body.Substring("deny ".Length).Trim();
            if (!await RemoveAllowedFriendAsync(riotId))
                await SendMessageFromFakePlayerAsync(riotId + " was not on your list.");
            return;
        }

        if (content.ToLower().Contains("offline"))
        {
            if (!Enabled)
                await SendMessageFromFakePlayerAsync("Deceive is now enabled.");
            OfflineStatus.PerformClick();
        }
        else if (content.ToLower().Contains("mobile"))
        {
            if (!Enabled)
                await SendMessageFromFakePlayerAsync("Deceive is now enabled.");
            MobileStatus.PerformClick();
        }
        else if (content.ToLower().Contains("online"))
        {
            if (!Enabled)
                await SendMessageFromFakePlayerAsync("Deceive is now enabled.");
            ChatStatus.PerformClick();
        }
        else if (content.ToLower().Contains("enable"))
        {
            if (Enabled)
                await SendMessageFromFakePlayerAsync("Deceive is already enabled.");
            else
                EnabledMenuItem.PerformClick();
        }
        else if (content.ToLower().Contains("disable"))
        {
            if (!Enabled)
                await SendMessageFromFakePlayerAsync("Deceive is already disabled.");
            else
                EnabledMenuItem.PerformClick();
        }
        else if (content.ToLower().Contains("status"))
        {
            if (Status == "chat")
                await SendMessageFromFakePlayerAsync("You are appearing online.");
            else
                await SendMessageFromFakePlayerAsync("You are appearing " + Status + ".");
        }
        else if (content.ToLower().Contains("help"))
        {
            await SendMessageFromFakePlayerAsync("You can send the following messages to quickly change Deceive settings: online/offline/mobile/enable/disable/status. " +
                                                 "To let a friend see your real status, send \"allow Name#TAG\"; send \"deny Name#TAG\" to undo it, or \"allowed\" to see the list. " +
                                                 "You can also tick friends in the tray icon under Friends Who See You Online > Choose Friends.");
        }
    }

    private async Task ChooseFriendsAsync()
    {
        var friends = Connections.ToList().SelectMany(connection => connection.FriendRiotIds);
        using var picker = new FriendPickerForm(friends, AllowedFriends);
        if (picker.ShowDialog() != DialogResult.OK)
            return;

        AllowedFriends = picker.SelectedFriends;
        Persistence.SetAllowedFriends(AllowedFriends);
        UpdateTray();
        // The broadcast in the resent presence also re-masks anyone who was unticked.
        await ResendPresenceAsync();
        await SendMessageFromFakePlayerAsync(AllowedFriends.Count == 0
            ? "Saved. No friends can see your real status."
            : "Saved. These friends see your real status: " + string.Join(", ", AllowedFriends));
    }

    private async Task AddAllowedFriendAsync(string riotId)
    {
        if (!riotId.Contains("#") || riotId.StartsWith("#") || riotId.EndsWith("#"))
        {
            await SendMessageFromFakePlayerAsync("Please use the full Riot ID, like \"allow Name#TAG\".");
            return;
        }

        if (AllowedFriends.Contains(riotId, StringComparer.OrdinalIgnoreCase))
        {
            await SendMessageFromFakePlayerAsync(riotId + " can already see your real status.");
            return;
        }

        AllowedFriends = AllowedFriends.Concat(new[] { riotId }).ToList();
        Persistence.SetAllowedFriends(AllowedFriends);
        UpdateTray();
        await ResendPresenceAsync();

        if (Connections.Count > 0 && !Connections.Any(connection => connection.HasFriend(riotId)))
            await SendMessageFromFakePlayerAsync("Added " + riotId + ", but they aren't in your friends list. Check the spelling.");
        else
            await SendMessageFromFakePlayerAsync(riotId + " can now see your real status.");
    }

    private async Task<bool> RemoveAllowedFriendAsync(string riotId)
    {
        var remaining = AllowedFriends.Where(id => !id.Equals(riotId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (remaining.Count == AllowedFriends.Count)
            return false;

        AllowedFriends = remaining;
        Persistence.SetAllowedFriends(AllowedFriends);
        UpdateTray();
        // The broadcast in the resent presence shows them your masked status again.
        await ResendPresenceAsync();
        await SendMessageFromFakePlayerAsync(riotId + " no longer sees your real status.");
        return true;
    }

    private async Task ResendPresenceAsync()
    {
        if (!Enabled)
            return;

        foreach (var connection in Connections)
            await connection.UpdateStatusAsync(Status);
    }

    private async Task SendIntroductionTextAsync()
    {
        Persistence.SetHasShownIntroduction();
        await SendMessageFromFakePlayerAsync("Welcome! Deceive is running and you are currently appearing " + Status +
                                             ". Despite what the game client may indicate, you are appearing offline to your friends unless you manually disable Deceive.");
        await Task.Delay(200);
        await SendMessageFromFakePlayerAsync(
            "If you want to invite others while being offline, you may need to disable Deceive for them to accept. You can enable Deceive again as soon as they are in your lobby.");
        await Task.Delay(200);
        await SendMessageFromFakePlayerAsync("To enable or disable Deceive, or to configure other settings, find Deceive in your tray icons.");
        await Task.Delay(200);
        await SendMessageFromFakePlayerAsync("Have fun!");
    }

    private async Task SendMessageFromFakePlayerAsync(string message)
    {
        foreach (var connection in Connections)
            await connection.SendMessageFromFakePlayerAsync(message);
    }

    private async Task UpdateStatusAsync(string newStatus)
    {
        foreach (var connection in Connections)
            await connection.UpdateStatusAsync(newStatus);

        if (newStatus == "chat")
            await SendMessageFromFakePlayerAsync("You are now appearing online.");
        else
            await SendMessageFromFakePlayerAsync("You are now appearing " + newStatus + ".");
    }

    private void LoadStatus()
    {
        var startupStatus = Persistence.GetStartupStatus();

        if (startupStatus is "chat" or "offline" or "mobile")
        {
            Status = startupStatus;
            return;
        }

        if (!File.Exists(StatusFile))
        {
            Status = "offline";
            return;
        }

        // "last" or unrecognized: use the saved session status.
        var saved = File.ReadAllText(StatusFile);
        Status = saved switch
        {
            "chat" => "chat",
            "mobile" => "mobile",
            _ => "offline"
        };
    }

    private async Task ShutdownIfNoReconnect()
    {
        if (ShutdownToken == null)
            ShutdownToken = new CancellationTokenSource();
        await Task.Delay(60_000, ShutdownToken.Token);

        Trace.WriteLine("Received no new connections after 60s, shutting down.");
        Environment.Exit(0);
    }

    private void SaveStatus() => File.WriteAllText(StatusFile, Status);
}
