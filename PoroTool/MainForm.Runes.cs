using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Auto runes: in champ select, once you have a champion, u.gg's most
    /// played rune page for that champion in your assigned role is written to
    /// the currently selected rune page (renamed "PoroTool: champion role").
    /// Other pages are never touched.
    /// </summary>
    public partial class MainForm
    {
        private const string RunePagePrefix = "PoroTool";

        private readonly object runesLock = new object();
        private string runesAppliedKey;        // "champion:position" of the last import (or the one running)
        private string runesPendingKey;
        private (long ChampionId, string Position) runesPending;
        private int runesWorkerRunning;

        /// <summary>Queues a rune import for the local player's current champion and role.</summary>
        private void QueueAutoRunes(JsonObject session, long myCell)
        {
            if (!(session.TryGetValue("myTeam", out var tv) && tv is JsonArray team)) return;

            var (championId, position) = LocalPick(team, myCell);
            if (championId <= 0) return;

            string key = championId + ":" + position.ToUpperInvariant();
            lock (runesLock)
            {
                if (key == runesAppliedKey || key == runesPendingKey) return;
                if (!Attempt("runes:" + key, 3)) return;   // per champ select
                runesPendingKey = key;
                runesPending = (championId, position);
            }

            if (Interlocked.CompareExchange(ref runesWorkerRunning, 1, 0) != 0) return;
            Task.Run(async () =>
            {
                while (true)
                {
                    (long ChampionId, string Position) next;
                    string nextKey;
                    lock (runesLock)
                    {
                        nextKey = runesPendingKey;
                        next = runesPending;
                        runesPendingKey = null;
                        if (nextKey == null)
                        {
                            Interlocked.Exchange(ref runesWorkerRunning, 0);
                            return;
                        }
                        runesAppliedKey = nextKey;
                    }

                    bool ok = false;
                    try { ok = await ApplyUggRunesAsync(next.ChampionId, next.Position); }
                    catch (Exception ex) { Log.Write("auto runes: " + ex.Message); }
                    // A failed import may be retried by the next session update.
                    if (!ok) lock (runesLock) if (runesAppliedKey == nextKey) runesAppliedKey = null;
                }
            });
        }

        /// <summary>The local player's champion (0 = none yet) and role in a champ-select team.</summary>
        private (long ChampionId, string Position) LocalPick(JsonArray team, long myCell)
        {
            long championId = 0;
            string position = "";
            foreach (var memberValue in team)
            {
                if (!(memberValue is JsonObject member) || LongOf(member, "cellId") != myCell) continue;
                championId = LongOf(member, "championId");
                // Before locking in, the hovered champion - runes are ready
                // by the time the pick is locked.
                if (championId <= 0) championId = LongOf(member, "championPickIntent");
                position = StringOf(member, "assignedPosition");
            }

            // Blind pick has no assigned role: use the queued primary role,
            // or (fill) the champion's most played one.
            if (string.IsNullOrEmpty(position) && liveSettings.RoleFirst != "FILL") position = liveSettings.RoleFirst;
            return (championId, position);
        }

        /// <summary>Forgets the last import, so the next champ select starts fresh.</summary>
        private void ResetAutoRunes()
        {
            lock (runesLock) { runesAppliedKey = null; runesPendingKey = null; }
        }

        private async Task<bool> ApplyUggRunesAsync(long championId, string position)
        {
            string name = await ChampionNameById(championId);
            UggRunes.RunePage page;
            try
            {
                page = await UggRunes.GetAsync(championId, position);
            }
            catch (HttpRequestException ex)
            {
                Log.Write("auto runes: " + ex.Message);
                SetStatusSafe("Auto runes: u.gg can't be reached.", StatusKind.Error);
                return false;
            }
            if (page == null)
            {
                SetStatusSafe("Auto runes: u.gg has no rune data for " + name + ".", StatusKind.Error);
                return true;   // retrying won't help
            }

            string problem = await WriteRunePageAsync(page, name);
            if (problem.Length > 0)
            {
                SetStatusSafe("Auto runes failed (" + problem + ").", StatusKind.Error);
                return false;
            }

            SetStatusSafe("Runes set from u.gg: " + name + " " + UggRunes.RoleLabel(page.Role) +
                          " (patch " + page.Patch + ", " + page.Matches.ToString("N0") + " games).", StatusKind.Success);
            return true;
        }

        /// <summary>
        /// Writes a rune page into the client, for the auto import and the
        /// export button. Returns what went wrong, "" when it worked.
        /// </summary>
        private async Task<string> WriteRunePageAsync(UggRunes.RunePage page, string championName, CancellationToken token = default)
        {
            var perkIds = await OrderPerksAsync(page, token);
            if (perkIds == null) return "could not read the rune trees from the client";

            string pageName = RunePagePrefix + ": " + championName + " " + UggRunes.RoleLabel(page.Role);
            var body = new JsonObject
            {
                ["name"] = pageName,
                ["primaryStyleId"] = page.PrimaryStyleId,
                ["subStyleId"] = page.SubStyleId,
                ["selectedPerkIds"] = ToJsonArray(perkIds),
                ["current"] = true,
            };

            // The currently selected page is overwritten (the user's choice);
            // a read-only one (Riot's preset pages) falls back to the first
            // editable page, and only with none at all is a page created.
            long targetId = 0;
            if (await league.Get("/lol-perks/v1/currentpage", token) is JsonObject current && BoolOf(current, "isEditable"))
                targetId = LongOf(current, "id");
            if (targetId <= 0 && await league.Get("/lol-perks/v1/pages", token) is JsonArray pages)
                targetId = pages.OfType<JsonObject>().Where(pg => BoolOf(pg, "isEditable")).Select(pg => LongOf(pg, "id")).FirstOrDefault();

            int status;
            string content;
            if (targetId > 0)
            {
                body["id"] = targetId;
                (status, content) = await league.Request("PUT", "/lol-perks/v1/pages/" + targetId, SimpleJson.SerializeObject(body), token);
                // PUT keeps the page but not necessarily the selection.
                if (status >= 200 && status < 300)
                    await league.Request("PUT", "/lol-perks/v1/currentpage", targetId.ToString(), token);
            }
            else
            {
                (status, content) = await league.Request("POST", "/lol-perks/v1/pages", SimpleJson.SerializeObject(body), token);
            }
            Log.Write("runes: '" + pageName + "' -> page " + targetId + " " + string.Join(",", perkIds) +
                      " -> HTTP " + status + " " + Log.Snippet(content));

            return status >= 200 && status < 300 ? "" : "HTTP " + status + ErrorDetail(content);
        }

        /// <summary>
        /// Puts the six runes in the order the client expects - primary tree
        /// top to bottom, then secondary - followed by the shards, using the
        /// client's own rune trees. Null when those can't be read.
        /// </summary>
        private async Task<List<long>> OrderPerksAsync(UggRunes.RunePage page, CancellationToken token)
        {
            if (!(await league.Get("/lol-perks/v1/styles", token) is JsonArray styles)) return null;

            var slotOf = new Dictionary<long, (long Style, int Slot)>();
            foreach (var styleValue in styles)
            {
                if (!(styleValue is JsonObject style)) continue;
                long styleId = LongOf(style, "id");
                if (!(style.TryGetValue("slots", out var sv) && sv is JsonArray slots)) continue;
                for (int i = 0; i < slots.Count; i++)
                {
                    if (!(slots[i] is JsonObject slot) || StringOf(slot, "type") == "kStatMod") continue;
                    if (!(slot.TryGetValue("perks", out var pv) && pv is JsonArray perks)) continue;
                    foreach (var perk in perks)
                    {
                        long id = Convert.ToInt64(perk);
                        if (!slotOf.ContainsKey(id)) slotOf[id] = (styleId, i);
                    }
                }
            }

            var known = page.Perks.Where(slotOf.ContainsKey).ToList();
            if (known.Count != page.Perks.Count) return null;

            var ordered = known.Where(id => slotOf[id].Style == page.PrimaryStyleId).OrderBy(id => slotOf[id].Slot)
                .Concat(known.Where(id => slotOf[id].Style == page.SubStyleId).OrderBy(id => slotOf[id].Slot))
                .ToList();
            if (ordered.Count != 6) return null;

            ordered.AddRange(page.Shards);
            return ordered;
        }

        private static JsonArray ToJsonArray(IEnumerable<long> values)
        {
            var array = new JsonArray();
            array.AddRange(values.Cast<object>());
            return array;
        }
    }
}
