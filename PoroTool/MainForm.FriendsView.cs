using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Friends cleanup view: the full friends list with checkboxes, a search
    /// filter, and bulk unfriend/block actions. A "never played with" filter
    /// was tried and removed: the client only keeps the recent ~100 games of
    /// match history, so it could never be accurate.
    /// </summary>
    public partial class MainForm
    {
        private sealed class FriendRow
        {
            public string Id;          // jid used by /lol-chat (puuid@region.pvp.net)
            public string Puuid;
            public string GameName;
            public string GameTag;
            public string Display;
            public string Note;
            public string Availability;
            public long LastSeenMs;
            public long SummonerId;
            public long Icon;
            public bool Selected;
        }

        private bool removingFriends;

        private void BuildFriendsView(Panel panel)
        {
            var token = viewCts.Token;
            var rows = new List<FriendRow>();
            bool busy = false;

            // ----- controls -----

            var table = new RowTable { Dock = DockStyle.Fill, CheckBoxes = true, Sortable = true, AccessibleName = "Friends", TabIndex = 1, BusyMessage = "Loading friends..." };
            table.AddColumn("Friend", 220, 3);
            table.AddColumn("Status", 160, 2);
            table.AddColumn("Note", 120, 3);

            var search = new SearchField("Search friends...", 220);
            var searchTextBox = search.Box;

            Button MakeButton(string text, int width)
            {
                var button = new PoroButton { Text = text, Size = new Size(width, 30) };
                Theme.StyleButton(button);
                return button;
            }
            var refreshButton = MakeButton("Refresh", 80);
            var selectAllButton = MakeButton("Select all", 86);
            var selectNoneButton = MakeButton("Select none", 96);

            var topBar = new BarPanel(DockStyle.Top) { TabIndex = 0 };
            topBar.AddLeft(BarPanel.Title("Friends cleanup"), search, selectAllButton, selectNoneButton)
                  .SetFill(BarPanel.Note("Ticks stay while you search. Select all takes only the search results."))
                  .AddRight(refreshButton);

            var countLabel = BarPanel.Note("Selected 0 of 0");

            var unfriendButton = new PoroButton { Text = "Unfriend selected", Size = new Size(150, 32), Enabled = false };
            Theme.StyleDangerButton(unfriendButton);
            var blockButton = new PoroButton { Text = "Block selected", Size = new Size(130, 32), Enabled = false };
            Theme.StyleDangerButton(blockButton);

            var bottomBar = new BarPanel(DockStyle.Bottom) { TabIndex = 2 };
            bottomBar.SetFill(countLabel).AddRight(unfriendButton, blockButton);

            panel.Controls.Add(table);
            panel.Controls.Add(bottomBar);
            panel.Controls.Add(topBar);

            // ----- helpers -----

            string Friends(int count) => count + (count == 1 ? " friend" : " friends");

            void UpdateCounts()
            {
                int selected = rows.Count(r => r.Selected);
                countLabel.Text = "Selected " + selected + " of " + rows.Count;
                unfriendButton.Enabled = blockButton.Enabled = selected > 0 && !busy;
            }

            void SetBusy(bool value)
            {
                busy = removingFriends = value;
                refreshButton.Enabled = selectAllButton.Enabled = selectNoneButton.Enabled =
                    table.Enabled = !value;
                UpdateCounts();
            }

            void FillList(Refill how)
            {
                string filter = searchTextBox.Text.Trim();
                var shown = rows.Where(row => filter.Length == 0 ||
                    row.Display.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    row.Note.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                shown.Sort((a, b) => CompareFriends(a, b, table.SortColumn, table.SortAscending));

                table.Message = rows.Count == 0 ? "No friends here." : "No friend matches the search.";
                table.SetRows(shown.ConvertAll(row => new RowTable.Row
                {
                    Cells = new[] { row.Display, FriendlyAvailability(row.Availability, row.LastSeenMs), row.Note },
                    Colors = new Color?[] { null, AvailabilityColor(row.Availability), null },
                    IconUrl = ProfileIconUrl + row.Icon + ".jpg",
                    Checked = row.Selected,
                    Tag = row
                }), how);
                UpdateCounts();
            }

            async Task LoadFriendsAsync()
            {
                if (rows.Count == 0) table.BusyMessage = "Loading friends...";
                try
                {
                    if (!(await league.Get("/lol-chat/v1/friends") is JsonArray friends))
                    {
                        if (table.IsDisposed) return;
                        table.Message = "Couldn't read the friends list.";
                        SetStatus("Could not read the friends list.", StatusKind.Error);
                        return;
                    }

                    var loaded = new List<FriendRow>();
                    foreach (JsonObject friend in friends)
                    {
                        string id = StringOf(friend, "id");
                        if (id.Length == 0) continue;

                        string name = FirstString(friend, "gameName", "name");
                        if (name.Length == 0) name = id.Split('@')[0];
                        string tag = StringOf(friend, "gameTag");

                        loaded.Add(new FriendRow
                        {
                            Id = id,
                            Puuid = StringOf(friend, "puuid"),
                            GameName = StringOf(friend, "gameName"),
                            GameTag = tag,
                            Display = tag.Length > 0 ? name + "#" + tag : name,
                            Note = StringOf(friend, "note"),
                            Availability = StringOf(friend, "availability"),
                            LastSeenMs = LongOf(friend, "lastSeenOnlineTimestamp"),
                            SummonerId = LongOf(friend, "summonerId"),
                            Icon = LongOf(friend, "icon")
                        });
                    }
                    loaded.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase));

                    if (token.IsCancellationRequested || table.IsDisposed) return;

                    bool first = rows.Count == 0;
                    var ticked = new HashSet<string>(rows.Where(r => r.Selected).Select(r => r.Id));
                    foreach (var row in loaded) row.Selected = ticked.Contains(row.Id);
                    rows = loaded;
                    FillList(first ? Refill.Arrive : Refill.KeepPlace);
                }
                catch (Exception ex)
                {
                    if (table.IsDisposed) return;
                    table.Message = "Couldn't load your friends.";
                    SetStatus("Loading friends failed: " + ex.Message, StatusKind.Error);
                }
            }

            async Task RemoveSelectedAsync(bool block)
            {
                if (!EnsureConnected()) return;

                var targets = rows.Where(r => r.Selected).ToList();
                if (targets.Count == 0) return;

                string names = string.Join("\n", targets.Take(12).Select(t => "•  " + t.Display));
                if (targets.Count > 12) names += "\n…and " + (targets.Count - 12) + " more";
                string question = (block
                    ? "Block " + Friends(targets.Count) + "? They are also removed from your friends list."
                    : "Remove " + Friends(targets.Count) + " from your friends list?")
                    + "\n\n" + names + "\n\nThis cannot be undone from Poro Tool.";
                if (!DarkDialog.Confirm(this, block ? "Block friends" : "Unfriend", question,
                                        (block ? "Block " : "Unfriend ") + targets.Count, danger: true))
                    return;

                SetBusy(true);
                int done = 0, failed = 0;
                try
                {
                    foreach (var target in targets)
                    {
                        if (token.IsCancellationRequested) break;

                        SetStatus((block ? "Blocking " : "Removing ") + (done + failed + 1) + "/" + targets.Count + ": " + target.Display);
                        try
                        {
                            bool success;
                            if (block)
                            {
                                var body = new JsonObject
                                {
                                    ["id"] = target.Id,
                                    ["pid"] = target.Id,
                                    ["puuid"] = target.Puuid,
                                    ["summonerId"] = target.SummonerId,
                                    ["gameName"] = target.GameName,
                                    ["gameTag"] = target.GameTag,
                                    ["name"] = "",
                                    ["icon"] = target.Icon
                                };
                                var (status, _) = await league.Request("POST", "/lol-chat/v1/blocked-players", SimpleJson.SerializeObject(body));
                                success = status >= 200 && status < 300;

                                // Blocking normally unfriends too; make sure it did.
                                if (success)
                                    await league.Request("DELETE", "/lol-chat/v1/friends/" + Uri.EscapeDataString(target.Id), null);
                            }
                            else
                            {
                                var (status, _) = await league.Request("DELETE", "/lol-chat/v1/friends/" + Uri.EscapeDataString(target.Id), null);
                                success = (status >= 200 && status < 300) || status == 404;
                            }

                            if (success) done++; else failed++;
                        }
                        catch
                        {
                            failed++;
                        }

                        await Task.Delay(50);   // don't hammer the client
                    }
                }
                finally
                {
                    if (!table.IsDisposed) SetBusy(false);
                }

                string verb = block ? "Blocked " : "Removed ";
                SetStatus(failed == 0
                    ? verb + Friends(done) + "."
                    : verb + Friends(done) + ", " + failed + " failed.", failed == 0 ? StatusKind.Success : StatusKind.Error);

                if (!token.IsCancellationRequested && !table.IsDisposed)
                    await LoadFriendsAsync();
            }

            // ----- events -----

            table.CheckedChanged += item =>
            {
                ((FriendRow)item.Tag).Selected = item.Checked;
                UpdateCounts();
            };
            table.SortChanged += () => FillList(Refill.Swap);

            searchTextBox.TextChanged += (s, e) => FillList(Refill.Swap);

            refreshButton.Click += async (s, e) =>
            {
                if (!EnsureConnected()) return;
                await LoadFriendsAsync();
            };

            selectAllButton.Click += (s, e) =>
            {
                // Applies to the visible (filtered) items only, on purpose.
                foreach (var item in table.Rows)
                    ((FriendRow)item.Tag).Selected = true;
                FillList(Refill.KeepPlace);
            };

            selectNoneButton.Click += (s, e) =>
            {
                foreach (var row in rows) row.Selected = false;
                FillList(Refill.KeepPlace);
            };

            unfriendButton.Click += async (s, e) => await RemoveSelectedAsync(block: false);
            blockButton.Click += async (s, e) => await RemoveSelectedAsync(block: true);

            if (EnsureConnected()) _ = LoadFriendsAsync();
        }

        private static string StringOf(JsonObject obj, string key)
        {
            return obj != null && obj.TryGetValue(key, out var value) ? value as string ?? "" : "";
        }

        private static long LongOf(JsonObject obj, string key)
        {
            if (obj == null || !obj.TryGetValue(key, out var value) || value == null) return 0;
            try { return Convert.ToInt64(value); } catch { return 0; }
        }

        private static string FriendlyAvailability(string availability, long lastSeenMs)
        {
            switch (availability)
            {
                case "chat": return "Online";
                case "away": return "Away";
                case "dnd": return "Busy / in game";
                case "mobile": return "Mobile";
                default:
                    return lastSeenMs == 0
                        ? "Offline"
                        : "Seen " + DateTimeOffset.FromUnixTimeMilliseconds(lastSeenMs).LocalDateTime.ToString("g");
            }
        }

        private static Color AvailabilityColor(string availability)
        {
            switch (availability)
            {
                case "chat": return Theme.Success;
                case "away": return Theme.Warning;
                case "dnd": case "mobile": return Theme.Info;
                default: return Theme.TextMuted;
            }
        }

        private static int CompareFriends(FriendRow a, FriendRow b, int column, bool ascending)
        {
            int result = column == 1 ? OfflineRank(a).CompareTo(OfflineRank(b))
                       : column == 2 ? string.Compare(a.Note, b.Note, StringComparison.OrdinalIgnoreCase) : 0;
            if (result == 0)
                result = string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase);
            return ascending ? result : -result;
        }

        // Online states first, then the most recently seen.
        private static long OfflineRank(FriendRow row)
        {
            return row.Availability != "offline" && row.Availability.Length > 0 ? long.MinValue : -row.LastSeenMs;
        }
    }
}
