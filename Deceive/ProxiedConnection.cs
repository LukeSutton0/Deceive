using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Deceive;

internal class ProxiedConnection
{
    private MainController MainController { get; set; }

    private SslStream Incoming { get; set; } = null!;
    private SslStream Outgoing { get; set; } = null!;
    private bool Connected { get; set; } = true;
    private string LastPresence { get; set; } = null!; // we resend this if the state changes
    private bool InsertedFakePlayer { get; set; } = false;
    private bool SentFakePlayerPresence { get; set; } = false;
    private string? ValorantVersion { get; set; } = null;

    // Friends from the roster, keyed by Riot ID ("Name#TAG", case-insensitive), mapped to their bare JID.
    private ConcurrentDictionary<string, string> FriendJidsByRiotId { get; } = new(StringComparer.OrdinalIgnoreCase);
    private string RosterBuffer { get; set; } = string.Empty; // holds a roster item split across reads
    private SemaphoreSlim OutgoingLock { get; } = new(1, 1);

    private static readonly Regex RosterItemRegex = new(@"<item\b([^>]*?)(?:/>|>(.*?)</item>)", RegexOptions.Singleline);
    private static readonly Regex RosterItemStartRegex = new(@"<item\b", RegexOptions.RightToLeft);
    private static readonly Regex IdElementRegex = new(@"<id\b([^>]*)>", RegexOptions.Singleline);

    internal event EventHandler? ConnectionErrored;

    internal ProxiedConnection(MainController main, SslStream incoming, SslStream outgoing)
    {
        MainController = main;
        Incoming = incoming;
        Outgoing = outgoing;
    }

    public void Start()
    {
        Task.Run(IncomingLoopAsync);
        Task.Run(OutgoingLoopAsync);
    }

    private async Task IncomingLoopAsync()
    {
        try
        {
            int byteCount;
            var bytes = new byte[8192 * 2];

            do
            {
                byteCount = await Incoming.ReadAsync(bytes, 0, bytes.Length);

                var content = Encoding.UTF8.GetString(bytes, 0, byteCount);

                // If this is possibly a presence stanza, rewrite it.
                if (content.Contains("<presence") && MainController.Enabled)
                {
                    Trace.WriteLine("<!--RC TO SERVER ORIGINAL-->" + content);
                    await PossiblyRewriteAndResendPresenceAsync(content, MainController.Status);
                }
                else if (content.Contains("41c322a1-b328-495b-a004-5ccd3e45eae8@eu1.pvp.net"))
                {
                    await MainController.HandleChatMessage(content);

                    //Don't send anything involving our fake user to chat servers
                    Trace.WriteLine("<!--RC TO SERVER REMOVED-->" + content);
                }
                else
                {
                    // Log before sending, so a send that never finishes still shows up in the log.
                    // Don't log anything that contains a JWT.
                    if (!content.Contains("token>")) Trace.WriteLine("<!--RC TO SERVER-->" + content);
                    await WriteOutgoingAsync(bytes, byteCount);
                }

                if (InsertedFakePlayer && !SentFakePlayerPresence)
                    await SendFakePlayerPresenceAsync();
            } while (byteCount != 0 && Connected);
        }
        catch (Exception e)
        {
            Trace.WriteLine("Incoming errored.");
            Trace.WriteLine(e);
        }
        finally
        {
            Trace.WriteLine("Incoming closed.");
            OnConnectionErrored();
        }
    }

    private async Task OutgoingLoopAsync()
    {
        try
        {
            int byteCount;
            var bytes = new byte[8192 * 2];

            do
            {
                byteCount = await Outgoing.ReadAsync(bytes, 0, bytes.Length);
                var content = Encoding.UTF8.GetString(bytes, 0, byteCount);
                var foundAllowedFriend = TrackRosterItems(content);

                // Insert fake player into roster
                const string roster = "<query xmlns='jabber:iq:riotgames:roster'>";
                if (!InsertedFakePlayer && content.Contains(roster))
                {
                    InsertedFakePlayer = true;
                    Trace.WriteLine("<!--SERVER TO RC ORIGINAL-->" + content);
                    content = content.Insert(content.IndexOf(roster, StringComparison.Ordinal) + roster.Length,
                        "<item jid='41c322a1-b328-495b-a004-5ccd3e45eae8@eu1.pvp.net' name='&#9;Deceive Active!' subscription='both' puuid='41c322a1-b328-495b-a004-5ccd3e45eae8'>" +
                        "<group priority='9999'>Deceive</group>" +
                        "<state>online</state>" +
                        "<id name='&#9;Deceive Active!' tagline='...'/>" +
                        "<lol name='&#9;Deceive Active!'/>" +
                        "<platforms><riot name='&#9;Deceive Active' tagline='...'/></platforms>" +
                        "</item>");
                    var contentBytes = Encoding.UTF8.GetBytes(content);
                    await Incoming.WriteAsync(contentBytes, 0, contentBytes.Length);
                    Trace.WriteLine("<!--DECEIVE TO RC-->" + content);
                }
                else
                {
                    await Incoming.WriteAsync(bytes, 0, byteCount);
                    Trace.WriteLine("<!--SERVER TO RC-->" + content);
                }

                // An allowed friend showed up in the roster after our presence was sent: send it again so they see us.
                if (foundAllowedFriend && MainController.Enabled)
                    await UpdateStatusAsync(MainController.Status);
            } while (byteCount != 0 && Connected);
        }
        catch (Exception e)
        {
            Trace.WriteLine("Outgoing errored.");
            Trace.WriteLine(e);
        }
        finally
        {
            Trace.WriteLine("Outgoing closed.");
            OnConnectionErrored();
        }
    }

    private async Task PossiblyRewriteAndResendPresenceAsync(string content, string targetStatus)
    {
        try
        {
            LastPresence = content;
            var wrappedContent = "<xml>" + content + "</xml>";
            var xml = XDocument.Load(new StringReader(wrappedContent));

            if (xml.Root is null)
                return;
            if (xml.Root.HasElements is false)
                return;

            var originalPresences = new List<XElement>();
            foreach (var presence in xml.Root.Elements())
            {
                if (presence.Name != "presence")
                    continue;
                if (presence.Attribute("to") is not null)
                {
                    if (MainController.ConnectToMuc)
                        continue;
                    presence.Remove();
                }
                else if (targetStatus != "chat")
                {
                    originalPresences.Add(new XElement(presence));
                }

                if (targetStatus != "chat" ||
                    presence.Element("games")?.Element("league_of_legends")?.Element("st")?.Value != "dnd")
                {
                    presence.Element("show")?.ReplaceNodes(targetStatus);
                    presence.Element("games")?.Element("league_of_legends")?.Element("st")?.ReplaceNodes(targetStatus);
                }

                if (targetStatus == "chat")
                    continue;
                presence.Element("status")?.Remove();

                if (targetStatus == "mobile")
                {
                    presence.Element("games")?.Element("league_of_legends")?.Element("p")?.Remove();
                    presence.Element("games")?.Element("league_of_legends")?.Element("m")?.Remove();
                }
                else
                {
                    presence.Element("games")?.Element("league_of_legends")?.Remove();
                }

                // Remove Legends of Runeterra presence
                presence.Element("games")?.Element("bacon")?.Remove();

                // Remove 2XKO presence
                presence.Element("games")?.Element("lion")?.Remove();

                // Remove Riot Client presence
                presence.Element("games")?.Element("keystone")?.Remove();
                presence.Element("games")?.Element("riot_client")?.Remove();

                // Remove Teamfight Tactics presence
                presence.Element("games")?.Element("teamfighttactics")?.Remove();

                // Extracts current VALORANT from the user's own presence, so that we can show a fake
                // player with the proper version and avoid "Version Mismatch" from being shown.
                //
                // This isn't technically necessary, but people keep coming in and asking whether
                // the scary red text means Deceive doesn't work, so might as well do this and
                // get a slightly better user experience.
                if (ValorantVersion is null)
                {
                    var valorantBase64 = presence.Element("games")?.Element("valorant")?.Element("p")?.Value;
                    if (!string.IsNullOrWhiteSpace(valorantBase64))
                    {
                        var valorantPresence = Encoding.UTF8.GetString(Convert.FromBase64String(valorantBase64));
                        var valorantJson = JsonSerializer.Deserialize<JsonNode>(valorantPresence);
                        ValorantVersion = valorantJson?["partyPresenceData"]?["partyClientVersion"]?.GetValue<string>();
                        Trace.WriteLine("Found VALORANT version: " + ValorantVersion);
                        // only resend
                        if (InsertedFakePlayer && ValorantVersion is not null)
                            await SendFakePlayerPresenceAsync();
                    }
                }

                // Remove VALORANT presence
                presence.Element("games")?.Element("valorant")?.Remove();
            }

            var sb = new StringBuilder();
            var xws = new XmlWriterSettings
            {
                OmitXmlDeclaration = true, Encoding = Encoding.UTF8, ConformanceLevel = ConformanceLevel.Fragment,
                Async = true
            };
            using (var xw = XmlWriter.Create(sb, xws))
            {
                foreach (var xElement in xml.Root.Elements())
                    xElement.WriteTo(xw);
            }

            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            await WriteOutgoingAsync(bytes, bytes.Length);
            Trace.WriteLine("<!--DECEIVE TO SERVER-->" + sb);

            // The broadcast above hides us from everyone, so it must go first: directed presence
            // sent afterwards shows our real status to allowed friends only.
            await SendDirectedPresenceToAllowedFriendsAsync(originalPresences);
        }
        catch (Exception e)
        {
            Trace.WriteLine(e);
            Trace.WriteLine("Error rewriting presence.");
        }
    }

    private async Task SendFakePlayerPresenceAsync()
    {
        SentFakePlayerPresence = true;
        // VALORANT requires a recent version to not display "Version Mismatch"
        var valorantPresence = Convert.ToBase64String(
            Encoding.UTF8.GetBytes("""
                                              {
                                               "isValid": true,
                                               "isIdle": false,
                                               "queueId": "competitive",
                                               "provisioningFlow": "Invalid",
                                               "partyId": "00000000-0000-0000-0000-000000000000",
                                               "partySize": 1,
                                               "maxPartySize": 5,
                                               "partyOwnerMatchScoreAllyTeam": 0,
                                               "partyOwnerMatchScoreEnemyTeam": 0,
                                               "premierPresenceData":
                                               {
                                                   "rosterId": "",
                                                   "rosterName": "Deceive is active. Ignore any version mismatch warnings.",
                                                   "rosterTag": "Deceive Active!",
                                                   "rosterType": "VCT",
                                                   "division": 0,
                                                   "score": 0,
                                                   "plating": 0,
                                                   "showAura": false,
                                                   "showTag": true,
                                                   "showPlating": false
                                               },
                                               "matchPresenceData":
                                               {
                                                   "sessionLoopState": "MENUS",
                                                   "provisioningFlow": "Invalid",
                                                   "matchMap": "",
                                                   "queueId": "competitive"
                                               },
                                               "partyPresenceData":
                                               {
                                                   "partyId": "00000000-0000-0000-0000-000000000000",
                                                   "isPartyOwner": true,
                                                   "partyState": "DEFAULT",
                                                   "partyAccessibility": "CLOSED",
                                                   "partyLFM": false,
                                                   "partyClientVersion": "{VERSION}",
                                                   "partyVersion": 1768830115681,
                                                   "partySize": 1,
                                                   "queueEntryTime": "0001.01.01-00.00.00",
                                                   "isPartyCrossPlayEnabled": false,
                                                   "isPlayerCrossPlayEnabled": false,
                                                   "partyPrecisePlatformTypes": 1,
                                                   "customGameName": "Deceive Active!",
                                                   "customGameTeam": "",
                                                   "maxPartySize": 5,
                                                   "tournamentId": "",
                                                   "rosterId": "",
                                                   "partyOwnerSessionLoopState": "MENUS",
                                                   "partyOwnerMatchMap": "",
                                                   "partyOwnerProvisioningFlow": "Invalid",
                                                   "partyOwnerMatchScoreAllyTeam": 0,
                                                   "partyOwnerMatchScoreEnemyTeam": 0
                                               },
                                               "playerPresenceData":
                                               {
                                                   "playerCardId": "893deca1-4123-9c1f-2985-aa9de74cb512",
                                                   "playerTitleId": "e3ca05a4-4e44-9afe-3791-7d96ca8f71fa",
                                                   "accountLevel": 999,
                                                   "competitiveTier": 0,
                                                   "leaderboardPosition": 0
                                               }
                                              }
                                   """.Replace("{VERSION}", ValorantVersion ?? "unknown"))
        );

        var randomStanzaId = Guid.NewGuid();
        var unixTimeMilliseconds = DateTimeOffset.Now.ToUnixTimeMilliseconds();

        var presenceMessage =
            $"<presence from='41c322a1-b328-495b-a004-5ccd3e45eae8@eu1.pvp.net/RC-Deceive' id='b-{randomStanzaId}'>" +
            "<games>" +
            $"<keystone><st>chat</st><s.t>{unixTimeMilliseconds}</s.t><s.p>keystone</s.p><pty/></keystone>" +
            $"<league_of_legends><st>chat</st><s.t>{unixTimeMilliseconds}</s.t><s.p>league_of_legends</s.p><s.c>live</s.c><p>{{&quot;pty&quot;:true}}</p></league_of_legends>" + // No Region s.r keeps it in the main "League" category rather than "Other Servers" in every region with "Group Games & Servers" active
            $"<valorant><st>chat</st><s.t>{unixTimeMilliseconds}</s.t><s.p>valorant</s.p><s.r>PC</s.r><p>{valorantPresence}</p><pty/></valorant>" +
            $"<bacon><st>chat</st><s.t>{unixTimeMilliseconds}</s.t><s.l>bacon_availability_online</s.l><s.p>bacon</s.p></bacon>" +
            "</games>" +
            "<show>chat</show>" +
            "<platform>riot</platform>" +
            "<status/>" +
            "</presence>";

        var bytes = Encoding.UTF8.GetBytes(presenceMessage);
        await Incoming.WriteAsync(bytes, 0, bytes.Length);
        Trace.WriteLine("<!--DECEIVE TO RC-->" + presenceMessage);
    }

    public async Task SendMessageFromFakePlayerAsync(string message)
    {
        if (!InsertedFakePlayer || !Connected)
            return;

        var stamp = DateTime.UtcNow.AddSeconds(1).ToString("yyyy-MM-dd HH:mm:ss.fff");

        var chatMessage =
            $"<message from='41c322a1-b328-495b-a004-5ccd3e45eae8@eu1.pvp.net/RC-Deceive' stamp='{stamp}' id='fake-{stamp}' type='chat'><body>{message}</body></message>";

        var bytes = Encoding.UTF8.GetBytes(chatMessage);
        await Incoming.WriteAsync(bytes, 0, bytes.Length);
        Trace.WriteLine("<!--DECEIVE TO RC-->" + chatMessage);
    }

    public async Task UpdateStatusAsync(string newStatus)
    {
        if (string.IsNullOrEmpty(LastPresence) || !Connected)
            return;

        await PossiblyRewriteAndResendPresenceAsync(LastPresence, newStatus);
    }

    public bool HasFriend(string riotId) => FriendJidsByRiotId.ContainsKey(riotId);

    public IReadOnlyList<string> FriendRiotIds => FriendJidsByRiotId.Keys.ToList();

    private async Task WriteOutgoingAsync(byte[] bytes, int count)
    {
        if (!await OutgoingLock.WaitAsync(TimeSpan.FromSeconds(10)))
        {
            Trace.WriteLine("Waited over 10s to send to the chat server; still waiting.");
            await OutgoingLock.WaitAsync();
        }

        try
        {
            await Outgoing.WriteAsync(bytes, 0, count);
        }
        finally
        {
            OutgoingLock.Release();
        }
    }

    private async Task SendDirectedPresenceToAllowedFriendsAsync(List<XElement> presences)
    {
        if (presences.Count == 0)
            return;

        var jids = MainController.AllowedFriends
            .Select(riotId => FriendJidsByRiotId.TryGetValue(riotId, out var jid) ? jid : null)
            .Where(jid => jid is not null)
            .Distinct()
            .ToList();
        if (jids.Count == 0)
            return;

        var sb = new StringBuilder();
        foreach (var jid in jids)
        {
            foreach (var presence in presences)
            {
                var directed = new XElement(presence);
                directed.SetAttributeValue("to", jid);
                directed.SetAttributeValue("id", "deceive-" + Guid.NewGuid());
                sb.Append(directed.ToString(SaveOptions.DisableFormatting));
            }
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        await WriteOutgoingAsync(bytes, bytes.Length);
        Trace.WriteLine("<!--DECEIVE TO SERVER (DIRECTED)-->" + sb);
    }

    // Records the JID of every friend in roster results and roster pushes. Returns whether an allowed friend was newly found.
    private bool TrackRosterItems(string content)
    {
        if (RosterBuffer.Length == 0 && !content.Contains("<item"))
            return false;

        var foundAllowedFriend = false;
        var buffer = RosterBuffer + content;
        var parsedUpTo = 0;

        foreach (Match match in RosterItemRegex.Matches(buffer))
        {
            parsedUpTo = match.Index + match.Length;

            var attributes = match.Groups[1].Value;
            var jid = GetXmlAttribute(attributes, "jid");
            if (jid is null)
                continue;
            jid = jid.Split('/')[0];

            if (GetXmlAttribute(attributes, "subscription") == "remove")
            {
                foreach (var entry in FriendJidsByRiotId.Where(entry => entry.Value == jid).ToList())
                    FriendJidsByRiotId.TryRemove(entry.Key, out _);
                continue;
            }

            var idMatch = IdElementRegex.Match(match.Groups[2].Value);
            var idAttributes = idMatch.Success ? idMatch.Groups[1].Value : attributes;
            var name = GetXmlAttribute(idAttributes, "name");
            var tagline = GetXmlAttribute(idAttributes, "tagline");
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(tagline))
                continue;

            var riotId = name + "#" + tagline;
            var isNew = !FriendJidsByRiotId.TryGetValue(riotId, out var previousJid) || previousJid != jid;
            FriendJidsByRiotId[riotId] = jid;

            if (isNew && MainController.AllowedFriends.Contains(riotId, StringComparer.OrdinalIgnoreCase))
                foundAllowedFriend = true;
        }

        // Keep an unfinished item for the next read, but never let the buffer grow without bound.
        var rest = buffer.Substring(parsedUpTo);
        var start = RosterItemStartRegex.Match(rest);
        RosterBuffer = start.Success && rest.Length - start.Index < 64 * 1024 ? rest.Substring(start.Index) : string.Empty;

        return foundAllowedFriend;
    }

    private static string? GetXmlAttribute(string attributes, string name)
    {
        var match = Regex.Match(attributes, $@"(?:^|\s){name}\s*=\s*(['""])(.*?)\1", RegexOptions.Singleline);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[2].Value) : null;
    }

    private int ClosedFlag;

    private void OnConnectionErrored()
    {
        Connected = false;

        // Both loops end up here; only close once.
        if (Interlocked.Exchange(ref ClosedFlag, 1) == 1)
            return;

        // Close both sides. If the chat server drops us but the Riot Client's side stays open,
        // the client never notices and never reconnects, and chat stays dead.
        Trace.WriteLine("Closing both sides of the chat connection so the client reconnects.");
        try { Incoming.Close(); } catch (Exception e) { Trace.WriteLine(e); }
        try { Outgoing.Close(); } catch (Exception e) { Trace.WriteLine(e); }

        ConnectionErrored?.Invoke(this, EventArgs.Empty);
    }
}