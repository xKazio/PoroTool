using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Purchase dates view: every owned champion with the date it was bought,
    /// searchable and sortable by either column.
    /// </summary>
    public partial class MainForm
    {
        private sealed class PurchaseRow
        {
            public long Id;
            public string Name;
            public long PurchasedMs;
        }

        private List<PurchaseRow> purchaseRows;

        private void BuildPurchaseDatesView(Panel panel)
        {
            var token = viewCts.Token;
            purchaseRows = null;

            var table = new RowTable { Dock = DockStyle.Fill, Sortable = true, AccessibleName = "Owned champions", TabIndex = 1, BusyMessage = "Loading champions..." };
            table.AddColumn("Champion", 220, 1);
            table.AddColumn("Purchased", 220, 1);
            table.SortBy(1, true);

            var search = new SearchField("Search champions...", 220);
            var count = BarPanel.Note();
            count.TextAlign = ContentAlignment.MiddleRight;
            var topBar = new BarPanel(DockStyle.Top) { TabIndex = 0 };
            topBar.AddLeft(BarPanel.Title("Purchase dates"), search).SetFill(count);

            void Fill(Refill how)
            {
                if (purchaseRows == null) return;
                FillPurchaseList(table, search.Box.Text, how);
                count.Text = table.Count == purchaseRows.Count ? purchaseRows.Count + " champions" : table.Count + " of " + purchaseRows.Count;
            }
            search.Box.TextChanged += (s, e) => Fill(Refill.Swap);
            table.SortChanged += () => Fill(Refill.Swap);

            panel.Controls.Add(table);
            panel.Controls.Add(topBar);

            LoadPurchaseDates(table, () => Fill(Refill.Arrive), token);
        }

        private async void LoadPurchaseDates(RowTable table, Action loaded, CancellationToken token)
        {
            void Fail(string message)
            {
                if (token.IsCancellationRequested || table.IsDisposed) return;
                table.Message = "Couldn't load your champions.";
                SetStatus(message, StatusKind.Error);
            }

            try
            {
                if (!(await league.Get("/lol-summoner/v1/current-summoner") is JsonObject summoner) || !summoner.ContainsKey("summonerId"))
                {
                    Fail("Could not read the current summoner.");
                    return;
                }
                long summonerId = Convert.ToInt64(summoner["summonerId"]);

                if (!(await league.Get("/lol-champions/v1/inventories/" + summonerId + "/champions") is JsonArray champions))
                {
                    Fail("Could not read the champion inventory.");
                    return;
                }

                // The client also lists copies of champions made for special modes
                // ("Jade_Annie", 60001), bought together with the original.
                var ids = new HashSet<long>(champions.OfType<JsonObject>().Select(c => LongOf(c, "id")));
                bool IsCopy(JsonObject champion)
                {
                    long original = LongOf(champion, "relatedPrimeItemId");
                    return original > 0 && original != LongOf(champion, "id") && ids.Contains(original);
                }

                var rows = new List<PurchaseRow>();
                foreach (JsonObject champion in champions)
                {
                    if (IsCopy(champion)) continue;
                    champion.TryGetValue("ownership", out var ownershipValue);
                    if (!(ownershipValue is JsonObject ownership)) continue;
                    ownership.TryGetValue("owned", out var owned);
                    if (!true.Equals(owned)) continue;

                    champion.TryGetValue("name", out var name);
                    champion.TryGetValue("purchased", out var purchasedMs);
                    rows.Add(new PurchaseRow
                    {
                        Id = LongOf(champion, "id"),
                        Name = name as string ?? "?",
                        PurchasedMs = purchasedMs == null ? 0 : Convert.ToInt64(purchasedMs)
                    });
                }

                if (token.IsCancellationRequested || table.IsDisposed) return;

                purchaseRows = rows;
                loaded();
            }
            catch (Exception ex)
            {
                Fail("Loading champions failed: " + ex.Message);
            }
        }

        private void FillPurchaseList(RowTable table, string filter, Refill how)
        {
            filter = filter.Trim();
            var shown = purchaseRows.FindAll(row => filter.Length == 0 || row.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
            shown.Sort((a, b) =>
            {
                // Champions without a date stay below the dated ones, whichever way round.
                bool byDate = table.SortColumn == 1;
                if (byDate && (a.PurchasedMs == 0) != (b.PurchasedMs == 0)) return a.PurchasedMs == 0 ? 1 : -1;
                int result = byDate ? a.PurchasedMs.CompareTo(b.PurchasedMs) : 0;
                if (result == 0) result = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                return table.SortAscending ? result : -result;
            });

            table.Message = purchaseRows.Count == 0 ? "No champions here." : "No champion matches the search.";
            table.SetRows(shown.ConvertAll(row => new RowTable.Row
            {
                // 0 means the champion was granted (reward/gift), not bought.
                Cells = new[] { row.Name, row.PurchasedMs == 0 ? "Granted" : DateTimeOffset.FromUnixTimeMilliseconds(row.PurchasedMs).LocalDateTime.ToString("g") },
                IconUrl = DataDragon.CommunityChampionIconUrl(row.Id)
            }), how);
        }

        private static void SetPlaceholder(TextBox textBox, string placeholder)
        {
            // net48 WinForms has no placeholder property; EM_SETCUEBANNER does it.
            NativeMethods.SendMessage(textBox.Handle, 0x1501, (IntPtr)1, placeholder);
        }

        private static class NativeMethods
        {
            [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        }
    }
}
