using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Discord Rich Presence: puts what you're doing in League on your own
    /// Discord profile - queue, lobby state, your summoner icon (or the
    /// champion / skin you're playing) and your rank.
    /// It connects to the Discord desktop app by itself and uses Riot's own
    /// "League of Legends" application id, so there is nothing to set up and
    /// the status looks exactly like the official one.
    /// </summary>
    public partial class MainForm
    {
        // Riot's own Discord application - this is what makes Discord label the
        // status "League of Legends" and show it on your profile.
        private const string LeagueAppId = "1402418696126992445";

        // Discord proxies plain https image urls, so the artwork comes straight
        // from Community Dragon instead of needing uploaded assets.
        // These crests are square and tightly cropped (the crest fills 40-75% of
        // the frame); the ranked-emblem art wastes 70-85% on transparent padding,
        // which left the rank almost invisible in Discord's small icon.
        private const string EmblemUrl = "https://raw.communitydragon.org/latest/plugins/rcp-fe-lol-shared-components/global/default/";
        private const string ProfileIconUrl = "https://raw.communitydragon.org/latest/plugins/rcp-be-lol-game-data/global/default/v1/profile-icons/";


        private DiscordRpc discord;

        // The champion and skin picked in the last champ select, so the image
        // still knows them once the game is running.
        private long discordChampionId;
        private long discordSkinId;
        private System.Windows.Forms.Timer discordTimer;
        private long? discordStartedAt;
        private string discordLastKey = "";

        // Discord view controls; null while the view is not on screen.
        private Label discordStateLabel;

        private static readonly Dictionary<long, string> QueueNames = new Dictionary<long, string>
        {
            { 420, "Ranked Solo/Duo" }, { 440, "Ranked Flex" }, { 400, "Normal Draft" },
            { 430, "Normal Blind" }, { 450, "ARAM" }, { 490, "Quickplay" },
            { 700, "Clash" }, { 1700, "Arena" }, { 1090, "TFT Normal" },
            { 1100, "TFT Ranked" }, { 1160, "TFT Double Up" }, { 830, "Co-op vs AI" },
            { 840, "Co-op vs AI" }, { 850, "Co-op vs AI" }, { 0, "Custom" },
        };

        private void InitDiscord()
        {
            discord = new DiscordRpc();

            discordTimer = new System.Windows.Forms.Timer { Interval = 5000 };
            discordTimer.Tick += (s, e) => _ = UpdateDiscordPresence();

            // On by default and self-connecting: nothing for the user to do.
            if (liveSettings.DiscordEnabled) StartDiscord(announce: false);
        }

        private void StartDiscord(bool announce)
        {
            if (DevMode.Active) return;
            discordStartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            discordLastKey = "";
            discordTimer.Start();

            // The first update connects (off the UI thread) and publishes.
            _ = UpdateDiscordPresence();
            if (announce) SetStatus("Discord status enabled. It shows up as soon as Discord is running.", StatusKind.Success);
        }

        private void StopDiscord(bool announce)
        {
            discordTimer?.Stop();
            try { discord?.ClearActivity(); } catch { }
            discord?.Disconnect();
            discordStartedAt = null;
            discordLastKey = "";
            UpdateDiscordUi("Off");
            if (announce) SetStatus("Discord status disabled.", StatusKind.Info);
        }

        private bool discordUpdating;
        // True once the presence was cleared because League isn't running.
        private bool discordCleared;

        private async Task UpdateDiscordPresence()
        {
            if (!liveSettings.DiscordEnabled || discordUpdating || DevMode.Active) return;
            discordUpdating = true;

            try
            {
                // Connecting probes ten pipes with a timeout each, which froze
                // the window for seconds while Discord was closed - off the UI thread.
                if (!discord.IsConnected && !await Task.Run(() => discord.Connect(LeagueAppId)))
                {
                    UpdateDiscordUi("Waiting for Discord...");
                    return;
                }

                // Without the League client there is nothing to show: no
                // "playing League" while it isn't even running.
                if (!league.IsConnected)
                {
                    if (!discordCleared)
                    {
                        await Task.Run(() => discord.ClearActivity());
                        discordCleared = true;
                        discordLastKey = "";
                    }
                    UpdateDiscordUi("Waiting for League...");
                    return;
                }

                string details, state, largeImage = "", largeText = "", smallImage = "", smallText = "";

                {
                    string phase = await league.Get("/lol-gameflow/v1/gameflow-phase") as string ?? "None";
                    details = await CurrentQueueNameAsync(phase);
                    state = await DiscordStateFor(phase);

                    var me = await league.Get("/lol-summoner/v1/current-summoner") as JsonObject;

                    bool hideName = liveSettings.DiscordHideName, skin = liveSettings.DiscordImage == "skin",
                         championArt = skin || liveSettings.DiscordImage == "champion";
                    long championId = 0, skinId = 0;
                    if (championArt || hideName) (championId, skinId) = await DiscordChampionAsync(phase, StringOf(me, "puuid"));

                    // Champion or skin art while a champion is known (champ
                    // select and in game); the summoner icon otherwise.
                    if (championArt) largeImage = await DiscordChampionImageAsync(championId, skinId, skin);

                    long iconId = LongOf(me, "profileIconId");
                    if (string.IsNullOrEmpty(largeImage) && iconId > 0) largeImage = ProfileIconUrl + iconId + ".jpg";
                    // Hovering the big image shows the Riot ID (Name#TAG), or
                    // the champion when the name is to stay hidden.
                    string gameName = StringOf(me, "gameName");
                    string tagLine = StringOf(me, "tagLine");
                    largeText = hideName ? championId > 0 ? GameAssets.ChampionName(championId) : ""
                              : string.IsNullOrEmpty(gameName) ? StringOf(me, "displayName")
                              : string.IsNullOrEmpty(tagLine) ? gameName : gameName + "#" + tagLine;

                    if (liveSettings.DiscordShowRank)
                    {
                        var rank = await CurrentRankAsync();
                        smallText = rank.Text;
                        if (!string.IsNullOrEmpty(rank.Tier)) smallImage = EmblemUrl + rank.Tier + ".png";

                        // Discord's activity card shows one tooltip for the whole
                        // picture - the rank crest sits on it and its own text never
                        // appears - so the rank goes into the big image's text too.
                        if (!string.IsNullOrEmpty(rank.Text))
                            largeText = string.IsNullOrEmpty(largeText) ? rank.Text : largeText + " · " + rank.Text;
                    }
                }

                // Restart the elapsed timer whenever the activity itself changes.
                string key = details + "|" + state + "|" + smallText;
                if (key != discordLastKey)
                {
                    discordLastKey = key;
                    discordStartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }

                // The pipe write can block while Discord is busy: off the UI thread.
                long? startedAt = discordStartedAt;
                await Task.Run(() => discord.SetActivity(details, state, startedAt,
                                                         largeImage, largeText, smallImage, smallText));
                discordCleared = false;

                UpdateDiscordUi(details + " - " + state);
            }
            catch
            {
                // Client or Discord went away mid-update; the next tick retries.
            }
            finally
            {
                discordUpdating = false;
            }
        }

        /// <summary>The champion and skin the player has in champ select or in game; 0 when there is none (yet).</summary>
        private async Task<(long ChampionId, long SkinId)> DiscordChampionAsync(string phase, string puuid)
        {
            long championId = 0, skinId = 0;
            try
            {
                switch (phase)
                {
                    case "ChampSelect":
                        if (await league.Get("/lol-champ-select/v1/session") is JsonObject session)
                        {
                            long cell = LongOf(session, "localPlayerCellId");
                            if (session.TryGetValue("myTeam", out var tv) && tv is JsonArray team)
                            {
                                foreach (JsonObject member in team)
                                {
                                    if (LongOf(member, "cellId") != cell) continue;
                                    championId = LongOf(member, "championId");
                                    // Before locking in, show the hovered champion.
                                    if (championId <= 0) championId = LongOf(member, "championPickIntent");
                                    skinId = LongOf(member, "selectedSkinId");
                                }
                            }
                        }
                        discordChampionId = championId;
                        discordSkinId = skinId;
                        break;

                    case "GameStart":
                    case "InProgress":
                    case "Reconnect":
                    case "WaitingForStats":
                    case "PreEndOfGame":
                    case "EndOfGame":
                        // The game session is authoritative (late trades and skin
                        // changes); the champ-select sample is the fallback.
                        (championId, skinId) = await GameChampionAsync(puuid);
                        if (championId > 0)
                        {
                            discordChampionId = championId;
                            discordSkinId = skinId;
                        }
                        else
                        {
                            championId = discordChampionId;
                            skinId = discordSkinId;
                        }
                        break;

                    default:
                        discordChampionId = discordSkinId = 0;
                        break;
                }
                return (championId, skinId);
            }
            catch
            {
                return (0, 0);
            }
        }

        /// <summary>Image url of a champion or its skin, or null without a champion.</summary>
        private static async Task<string> DiscordChampionImageAsync(long championId, long skinId, bool skin)
        {
            if (championId <= 0) return null;
            if (skin)
            {
                // Base skin when no skin is chosen yet.
                if (skinId <= 0 || skinId / 1000 != championId) skinId = championId * 1000;
                try
                {
                    string tile = await DataDragon.GetSkinTileUrlAsync(championId, skinId);
                    if (!string.IsNullOrEmpty(tile)) return tile;
                }
                catch { }
            }
            return DataDragon.CommunityChampionIconUrl(championId);
        }

        /// <summary>The local player's champion and skin from the running game's session.</summary>
        private async Task<(long ChampionId, long SkinId)> GameChampionAsync(string puuid)
        {
            if (string.IsNullOrEmpty(puuid)) return (0, 0);
            if (!(await league.Get("/lol-gameflow/v1/session") is JsonObject session) ||
                !(session.TryGetValue("gameData", out var gd) && gd is JsonObject gameData) ||
                !(gameData.TryGetValue("playerChampionSelections", out var sv) && sv is JsonArray selections))
                return (0, 0);

            foreach (JsonObject selection in selections)
            {
                if (!string.Equals(StringOf(selection, "puuid"), puuid, StringComparison.OrdinalIgnoreCase)) continue;
                long championId = LongOf(selection, "championId");
                if (championId <= 0) break;
                return (championId, championId * 1000 + LongOf(selection, "selectedSkinIndex"));
            }
            return (0, 0);
        }

        private async Task<string> DiscordStateFor(string phase)
        {
            switch (phase)
            {
                case "Lobby":
                    var lobby = await league.Get("/lol-lobby/v2/lobby") as JsonObject;
                    int members = 1, max = 0;
                    if (lobby != null)
                    {
                        if (lobby.TryGetValue("members", out var mv) && mv is JsonArray list) members = list.Count;
                        if (lobby.TryGetValue("gameConfig", out var gv) && gv is JsonObject config)
                            max = (int)LongOf(config, "maxLobbySize");
                    }
                    return max > 0 ? "In Lobby (" + members + "/" + max + ")" : "In Lobby";
                case "Matchmaking": return "In Queue";
                case "ReadyCheck": return "Match Found";
                case "ChampSelect": return "In Champion Select";
                case "GameStart":
                case "InProgress": return "In Game";
                case "WaitingForStats":
                case "PreEndOfGame":
                case "EndOfGame": return "Post-Game";
                default: return "In Client";
            }
        }

        private async Task<string> CurrentQueueNameAsync(string phase)
        {
            if (phase == "None" || phase == "") return "League of Legends";

            try
            {
                long queueId = -1;

                if (await league.Get("/lol-gameflow/v1/session") is JsonObject session &&
                    session.TryGetValue("gameData", out var gd) && gd is JsonObject gameData &&
                    gameData.TryGetValue("queue", out var qv) && qv is JsonObject queue)
                {
                    string name = StringOf(queue, "name");
                    if (!string.IsNullOrEmpty(name) && name != "Custom") return name;
                    queueId = LongOf(queue, "id");
                }

                if (queueId <= 0 && await league.Get("/lol-lobby/v2/lobby") is JsonObject lobby &&
                    lobby.TryGetValue("gameConfig", out var gv) && gv is JsonObject config)
                {
                    queueId = LongOf(config, "queueId");
                }

                if (QueueNames.TryGetValue(queueId, out var mapped)) return mapped;
            }
            catch { }

            return "League of Legends";
        }

        private async Task<(string Tier, string Text)> CurrentRankAsync()
        {
            try
            {
                if (!(await league.Get("/lol-ranked/v1/current-ranked-stats") is JsonObject stats)) return ("", "");
                if (!(stats.TryGetValue("queueMap", out var qm) && qm is JsonObject queueMap)) return ("", "");
                if (!(queueMap.TryGetValue(liveSettings.DiscordRankQueue, out var qv) && qv is JsonObject queue)) return ("", "");

                string tier = StringOf(queue, "tier");
                // Unranked has no emblem art, so it only shows as text.
                if (string.IsNullOrEmpty(tier) || tier == "NA" || tier == "NONE") return ("", "Unranked");

                string division = StringOf(queue, "division");
                long lp = LongOf(queue, "leaguePoints");

                string pretty = Capitalize(tier);
                // Apex tiers report division "NA" and don't show one in the client.
                if (!string.IsNullOrEmpty(division) && division != "NA") pretty += " " + division;

                return (tier.ToLowerInvariant(), pretty + ": " + lp + " LP");
            }
            catch
            {
                return ("", "");
            }
        }

        private static string Capitalize(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return char.ToUpperInvariant(value[0]) + value.Substring(1).ToLowerInvariant();
        }

        // ---------- View ----------

        private void BuildDiscordView(Panel panel)
        {
            // ----- Status -----

            var statusCard = new Card("Status");
            FitToCard(statusCard);

            var enabled = new RowSwitch { Checked = liveSettings.DiscordEnabled };
            enabled.CheckedChanged += (s, e) =>
            {
                liveSettings.DiscordEnabled = enabled.Checked;
                liveSettings.Save();
                if (enabled.Checked) StartDiscord(announce: true);
                else StopDiscord(announce: true);
            };

            discordStateLabel = new WrapLabel
            {
                Font = Theme.CardStrongFont,
                ForeColor = Theme.TextPrimary,
                Margin = new Padding(0, 0, 0, Theme.Space3),
                Text = "Status: " + (liveSettings.DiscordEnabled ? "starting..." : "Off")
            };

            statusCard.Body.Controls.Add(MakeCardText(
                "Shows League on your own Discord profile: queue, lobby state, a picture and your rank. " +
                "It connects to Discord by itself; there is nothing to set up. " +
                "Nothing shows while League isn't running."));
            statusCard.Body.Controls.Add(MakeSwitchRow(enabled, "Show my League status on Discord"));
            statusCard.Body.Controls.Add(discordStateLabel);
            statusCard.Body.Controls.Add(MakeCardText(
                "Tip: League can set its own Discord status too. Turn that off in the client " +
                "(Settings > Discord) so you don't see it twice."));

            // ----- Rank -----

            var rankCard = new Card("Rank");
            FitToCard(rankCard);
            var rankCardBody = rankCard.Body;

            var showRank = new RowSwitch { Checked = liveSettings.DiscordShowRank };
            showRank.CheckedChanged += (s, e) => { liveSettings.DiscordShowRank = showRank.Checked; liveSettings.Save(); discordLastKey = ""; };

            var rankQueueBox = new PoroComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 0, 0, 10) };
            Theme.StyleComboBox(rankQueueBox);
            rankQueueBox.Items.Add(new Choice("Solo/Duo", "RANKED_SOLO_5x5"));
            rankQueueBox.Items.Add(new Choice("Flex", "RANKED_FLEX_SR"));
            rankQueueBox.Items.Add(new Choice("TFT", "RANKED_TFT"));
            for (int i = 0; i < rankQueueBox.Items.Count; i++)
                if (((Choice)rankQueueBox.Items[i]).Value == liveSettings.DiscordRankQueue) rankQueueBox.SelectedIndex = i;
            if (rankQueueBox.SelectedIndex < 0) rankQueueBox.SelectedIndex = 0;
            rankQueueBox.SelectedIndexChanged += (s, e) =>
            {
                if (rankQueueBox.SelectedItem is Choice c) { liveSettings.DiscordRankQueue = c.Value; liveSettings.Save(); discordLastKey = ""; }
            };

            rankCardBody.Controls.Add(MakeCardText("The crest sits in the corner of the picture. Hovering the picture shows the rank, too."));
            rankCardBody.Controls.Add(MakeSwitchRow(showRank, "Show my rank on the small icon"));
            rankCardBody.Controls.Add(MakeLabeled("Rank to show", rankQueueBox));

            // ----- Picture -----

            var pictureCard = new Card("Picture");
            FitToCard(pictureCard);

            var imageBox = new PoroComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 0, 0, 10) };
            Theme.StyleComboBox(imageBox);
            imageBox.Items.Add(new Choice("Summoner icon", "summoner"));
            imageBox.Items.Add(new Choice("Champion icon", "champion"));
            imageBox.Items.Add(new Choice("Champion skin", "skin"));
            for (int i = 0; i < imageBox.Items.Count; i++)
                if (((Choice)imageBox.Items[i]).Value == liveSettings.DiscordImage) imageBox.SelectedIndex = i;
            if (imageBox.SelectedIndex < 0) imageBox.SelectedIndex = 0;
            imageBox.SelectedIndexChanged += (s, e) =>
            {
                if (imageBox.SelectedItem is Choice c)
                {
                    liveSettings.DiscordImage = c.Value;
                    liveSettings.Save();
                    _ = UpdateDiscordPresence();
                }
            };

            var hideNameSwitch = new RowSwitch { Checked = liveSettings.DiscordHideName };
            hideNameSwitch.CheckedChanged += (s, e) =>
            {
                liveSettings.DiscordHideName = hideNameSwitch.Checked;
                liveSettings.Save();
                _ = UpdateDiscordPresence();
            };

            pictureCard.Body.Controls.Add(MakeCardText(
                "Champion and skin show up from champ select through the end of the game; " +
                "the rest of the time it's your summoner icon."));
            pictureCard.Body.Controls.Add(MakeLabeled("Big image", imageBox));
            var hoverText = MakeCardText("Hovering the picture shows your Riot ID. Hide it, and the champion you're playing shows up there instead.");
            hoverText.Margin = new Padding(0, 6, 0, hoverText.Margin.Bottom);
            pictureCard.Body.Controls.Add(hoverText);
            pictureCard.Body.Controls.Add(MakeSwitchRow(hideNameSwitch, "Hide my name"));

            ShowCards(panel, statusCard, rankCard, pictureCard);
        }

        private void UpdateDiscordUi(string text)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)(() => UpdateDiscordUi(text))); } catch { }
                return;
            }

            var label = discordStateLabel;
            if (label == null || label.IsDisposed) return;
            label.Text = "Status: " + text;
        }
    }
}
