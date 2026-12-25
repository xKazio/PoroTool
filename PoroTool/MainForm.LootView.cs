using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Loot view: pick a category, choose how much of each shard to use, and
    /// disenchant, upgrade or forge it all in one go.
    /// </summary>
    public partial class MainForm
    {
        private const string DisenchantLabel = "Disenchant";
        private const string UpgradeLabel = "Upgrade";
        private const string ForgeEmoteLabel = "Forge into permanent";
        private const string ForgeEggLabel = "Forge into egg";

        private static readonly Dictionary<string, string> RecipeTypeByLabel = new Dictionary<string, string>
        {
            { DisenchantLabel, "DISENCHANT" },
            { UpgradeLabel, "UPGRADE" },
            { ForgeEmoteLabel, "FORGE" },
            { ForgeEggLabel, "FORGE" },
        };

        private enum LootCategory { None, Champion, Skin, Emote, Wardskin, Icon, Companion, Eternals, Chest }
        private readonly Dictionary<string, List<JsonObject>> lootByCategory = new Dictionary<string, List<JsonObject>>();
        private readonly Dictionary<string, List<string>> queuedCrafts = new Dictionary<string, List<string>>();

        private LootCategory currentCategory = LootCategory.None;
        private string currentCategoryKey;
        private string selectedRecipeLabel;

        private const string LootItemIconUrl = "https://raw.communitydragon.org/latest/plugins/rcp-fe-lol-loot/global/default/assets/loot_item_icons/";
        private JsonObject lootTranslations;
        private List<Tuple<string, JsonObject>> chestRecipes = new List<Tuple<string, JsonObject>>();

        // Loot view controls; null while the view is not on screen.
        private FlowLayoutPanel outputPanel;      // chests: recipe and repeat, for the material chosen in chestTable
        private RowTable chestTable;
        private Panel chestArea;                  // holds the two
        private FlowLayoutPanel processOptions;
        private LootGrid lootGrid;                // everything else: one cell per shard
        private Label lootSummary;
        private Button processButton, useAllButton, useNoneButton;
        private readonly Dictionary<string, Button> lootChips = new Dictionary<string, Button>();
        private int lootRequest;                  // goes up with every category click; older answers are dropped
        private bool processingLoot;
        // The last answer: every category is in it, so changing between them doesn't wait.
        private Dictionary<string, List<JsonObject>> lootCache;
        private DateTime lootCacheUtc;

        private void BuildLootView(Panel panel)
        {
            currentCategory = LootCategory.None;
            currentCategoryKey = null;

            var chips = new BarPanel(DockStyle.Top);
            lootChips.Clear();
            void AddChip(string text, string key, LootCategory category)
            {
                var chip = new PoroButton { Text = text, Size = new Size(Draw.TextWidth(text, Theme.ButtonFont) + 26, 30) };
                Theme.StyleButton(chip);
                chip.Click += async (s, e) => await ShowCategory(key, category);
                lootChips.Add(key, chip);
                chips.AddLeft(chip);
            }
            AddChip("Champions", "CHAMPION", LootCategory.Champion);
            AddChip("Skins", "SKIN", LootCategory.Skin);
            AddChip("Emotes", "EMOTE", LootCategory.Emote);
            AddChip("Wards", "WARDSKIN", LootCategory.Wardskin);
            AddChip("Icons", "SUMMONERICON", LootCategory.Icon);
            AddChip("Companions", "COMPANION", LootCategory.Companion);
            AddChip("Eternals", "ETERNALS", LootCategory.Eternals);
            AddChip("Chests", "CHEST", LootCategory.Chest);

            lootGrid = new LootGrid { Dock = DockStyle.Fill };
            lootGrid.AmountsChanged += UpdateLootSummary;

            chestTable = new RowTable { Dock = DockStyle.Fill, SingleChoice = true, AccessibleName = "Chests, keys and tokens", TabIndex = 0 };
            chestTable.AddColumn("Material", 180, 3);
            chestTable.AddColumn("Owned", 60, 1);
            chestTable.CheckedChanged += OnChestMaterialChanged;
            var recipeCard = new Card("Open or forge") { Dock = DockStyle.Right, Width = 340, Margin = Padding.Empty, TabIndex = 1 };
            outputPanel = recipeCard.Body;
            chestArea = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Canvas, Visible = false };
            chestArea.Controls.Add(chestTable);
            chestArea.Controls.Add(new Panel { Dock = DockStyle.Right, Width = Theme.Space3, BackColor = Theme.Canvas });
            chestArea.Controls.Add(recipeCard);

            useAllButton = new PoroButton { Text = "Use all", Size = new Size(76, 32) };
            Theme.StyleButton(useAllButton);
            useAllButton.Click += (s, e) => lootGrid.SetAll(true);
            useNoneButton = new PoroButton { Text = "Use none", Size = new Size(84, 32) };
            Theme.StyleButton(useNoneButton);
            useNoneButton.Click += (s, e) => lootGrid.SetAll(false);

            processOptions = new FlowLayoutPanel
            {
                Size = new Size(0, 32), WrapContents = false, Margin = Padding.Empty, BackColor = Theme.Canvas
            };
            processButton = new PoroButton { Text = "Process", Size = new Size(134, 32) };
            Theme.StylePrimaryButton(processButton);
            processButton.Click += processButton_Click;

            lootSummary = BarPanel.Note();
            var actions = new BarPanel(DockStyle.Bottom) { TabIndex = 2 };
            actions.AddLeft(useAllButton, useNoneButton).SetFill(lootSummary).AddRight(processOptions, processButton);

            panel.Controls.Add(lootGrid);
            panel.Controls.Add(chestArea);
            panel.Controls.Add(actions);
            panel.Controls.Add(chips);
            chips.TabIndex = 0;
            lootGrid.TabIndex = chestArea.TabIndex = 1;

            // The tab can open by itself while the client is still starting its loot service.
            _ = ShowCategory("CHAMPION", LootCategory.Champion, retries: 3);
        }

        private async Task ShowCategory(string categoryKey, LootCategory category, bool afterProcessing = false, int retries = 0)
        {
            if (outputPanel == null || !EnsureConnected()) return;

            int request = ++lootRequest;
            var view = outputPanel;
            bool Stale() => request != lootRequest || view != outputPanel || view.IsDisposed;

            // Nothing can be processed until this category is on screen.
            currentCategory = LootCategory.None;
            currentCategoryKey = null;
            foreach (var chip in lootChips) MarkSelected(chip.Value, chip.Key == categoryKey);
            bool fresh = !afterProcessing && lootCache != null && DateTime.UtcNow - lootCacheUtc < TimeSpan.FromMinutes(1);
            if (!afterProcessing)
            {
                if (!fresh)
                {
                    ClearOutputPanel();
                    lootGrid.SetRows(new List<LootGrid.Row>(), Refill.Swap);
                    lootGrid.BusyMessage = "Loading...";
                    ShowChests(false);
                }
                FillProcessOptions(category);
            }
            UpdateLootSummary();

            Dictionary<string, List<JsonObject>> loot;
            try
            {
                loot = fresh ? lootCache : await ReadLoot();
                if (!fresh) (lootCache, lootCacheUtc) = (loot, DateTime.UtcNow);
                if (category == LootCategory.Chest && loot.TryGetValue(categoryKey, out var chests) && chests.Any(c => StringOf(c, "localizedName").Length == 0))
                    await LoadTranslationsFromCommunityDragon();
            }
            catch (Exception ex)
            {
                if (Stale()) return;
                if (retries > 0)
                {
                    await Task.Delay(2000);
                    if (Stale()) return;
                    if (league.IsConnected)
                    {
                        await ShowCategory(categoryKey, category, afterProcessing, retries - 1);
                        return;
                    }
                }
                lootGrid.SetRows(new List<LootGrid.Row>(), Refill.Swap);
                lootGrid.Message = "Couldn't load your loot.";
                SetStatus("Loading loot failed: " + ex.Message, StatusKind.Error);
                return;
            }
            if (Stale()) return;

            lootByCategory.Clear();
            foreach (var entry in loot) lootByCategory.Add(entry.Key, entry.Value);
            ClearOutputPanel();

            if (!lootByCategory.TryGetValue(categoryKey, out var items))
            {
                ShowChests(false);
                lootGrid.SetRows(new List<LootGrid.Row>(), Refill.Arrive);
                lootGrid.Message = "Nothing here.";
                UpdateLootSummary();
                if (!afterProcessing) SetStatus("No loot found in this category.");   // else it says how the processing went
                return;
            }

            if (category == LootCategory.Chest) RenderChests(items, afterProcessing ? Refill.KeepPlace : Refill.Arrive);
            else lootGrid.SetRows(items.ConvertAll(item => ToLootRow(item, use: !afterProcessing)), afterProcessing ? Refill.KeepPlace : fresh ? Refill.Swap : Refill.Arrive);
            ShowChests(category == LootCategory.Chest);

            currentCategory = category;
            currentCategoryKey = categoryKey;
            UpdateLootSummary();
        }

        private void ShowChests(bool chests)
        {
            chestArea.Visible = chests;
            lootGrid.Visible = !chests;
        }

        private void ClearOutputPanel()
        {
            while (outputPanel.Controls.Count > 0) outputPanel.Controls[0].Dispose();   // disposing also removes it
        }

        /// <summary>Everything owned, by category. Throws when the client doesn't answer with loot: that is not "no loot".</summary>
        private async Task<Dictionary<string, List<JsonObject>>> ReadLoot()
        {
            // ConfigureAwait(false): the answer is big, so it is parsed off the UI thread.
            var (status, content) = await league.Request("GET", "/lol-loot/v1/player-loot-map", null).ConfigureAwait(false);
            if (status != 200) throw new InvalidOperationException("HTTP " + status + ErrorDetail(content));
            if (!(SimpleJson.DeserializeObject(content) is JsonObject playerLoot)) throw new InvalidOperationException("the client sent no loot list");
            playerLoot.Remove("");

            var loot = new Dictionary<string, List<JsonObject>>();

            foreach (var entry in playerLoot)
            {
                if (!(entry.Value is JsonObject item)) continue;
                string category = StringOf(item, "displayCategories");
                if (category.Equals("")) category = "Unknown";

                if (!loot.TryGetValue(category, out var items))
                {
                    items = new List<JsonObject>();
                    loot.Add(category, items);
                }
                items.Add(item);
            }
            return loot;
        }

        private void FillProcessOptions(LootCategory category)
        {
            while (processOptions.Controls.Count > 0) processOptions.Controls[0].Dispose();
            selectedRecipeLabel = null;

            string[] labels;
            switch (category)
            {
                case LootCategory.Chest:
                    labels = new string[0];   // the recipe is picked next to the material
                    break;
                case LootCategory.Companion:
                    labels = new[] { ForgeEggLabel };
                    break;
                case LootCategory.Emote:
                    labels = new[] { DisenchantLabel, ForgeEmoteLabel };
                    break;
                default:
                    labels = new[] { DisenchantLabel, UpgradeLabel };
                    break;
            }

            int width = 0;
            foreach (string label in labels)
            {
                var option = new PoroButton
                {
                    Text = label,
                    Size = new Size(Draw.TextWidth(label, Theme.ButtonFont) + 28, 32),
                    Margin = new Padding(width == 0 ? 0 : Theme.Space2, 0, 0, 0)
                };
                Theme.StyleButton(option);
                option.Click += (s, e) => SelectProcessOption((Button)s);
                processOptions.Controls.Add(option);
                width += option.Width + option.Margin.Left;
            }
            processOptions.Width = width;
        }

        private void SelectProcessOption(Button option)
        {
            selectedRecipeLabel = option.Text;
            foreach (Button other in processOptions.Controls) MarkSelected(other, other == option);
            UpdateLootSummary();
        }

        private static void MarkSelected(Button button, bool selected)
        {
            button.FlatAppearance.BorderColor = selected ? Theme.Pink : Theme.Hairline;
            button.BackColor = selected ? Theme.SurfaceHover : Theme.Surface;
            button.ForeColor = selected ? Theme.Pink : Theme.TextPrimary;
            button.AccessibleDescription = selected ? "Selected" : null;
        }

        private void UpdateLootSummary()
        {
            if (outputPanel == null || lootSummary.IsDisposed) return;
            useAllButton.Visible = useNoneButton.Visible = !chestArea.Visible;   // there is nothing to tick among the chests
            bool shards = currentCategory != LootCategory.None && currentCategory != LootCategory.Chest;
            useAllButton.Enabled = useNoneButton.Enabled = shards;
            processButton.Enabled = currentCategory != LootCategory.None && !processingLoot;
            if (!shards)
            {
                lootSummary.Text = "";
                processButton.Text = "Process";
                return;
            }
            long owned = lootGrid.Rows.Sum(r => r.Count), used = lootGrid.Rows.Sum(r => r.Amount);
            // The button says what it will do: "Disenchant 13".
            processButton.Text = selectedRecipeLabel == null ? "Process" : selectedRecipeLabel.Split(' ')[0] + " " + used.ToString("N0");
            lootSummary.Text = "Using " + used + " of " + owned + " (" + lootGrid.Rows.Count + " different)";
        }

        // After processing, use is false: what is left was left out on purpose, so the next click must not use it up.
        private static LootGrid.Row ToLootRow(JsonObject item, bool use)
        {
            string name = StringOf(item, "localizedName");
            if (name.Equals("")) name = StringOf(item, "itemDesc");
            if (name.Equals("")) name = StringOf(item, "lootName");

            string type = StringOf(item, "type");
            long count = LongOf(item, "count"), championId = LongOf(item, "storeItemId");
            string picture = StringOf(item, "tilePath");
            bool permanent = type == "SKIN" || type == "CHAMPION" || type == "WARDSKIN";   // their shards end in _RENTAL
            return new LootGrid.Row
            {
                LootId = StringOf(item, "lootId"),
                Name = name,
                Detail = (type == "SKIN_RENTAL" ? "Shard, " : permanent ? "Permanent, " : "") + count + " owned",
                IconUrl = type.StartsWith("CHAMPION_RENTAL") || type == "CHAMPION" ? DataDragon.CommunityChampionIconUrl(championId)
                        : picture.Length > 0 ? LootAssetUrl(picture) : null,
                Count = count,
                Permanent = permanent,
                Amount = use && type != "SKIN" ? count : 0   // a permanent skin is only used when it was ticked by hand
            };
        }

        /// <summary>Public copy of a picture the client names by its own path ("/lol-game-data/assets/...").</summary>
        private static string LootAssetUrl(string path)
        {
            const string prefix = "/lol-game-data/assets/";
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) path = path.Substring(prefix.Length);
            return "https://raw.communitydragon.org/latest/plugins/rcp-be-lol-game-data/global/default/" + path.TrimStart('/').ToLowerInvariant();
        }

        private void RenderChests(List<JsonObject> items, Refill how)
        {
            chestTable.SetRows(items.ConvertAll(item =>
            {
                long count = LongOf(item, "count");
                var material = new Material(count, ChestItemName(item), StringOf(item, "lootId"));
                return new RowTable.Row
                {
                    Cells = new[] { material.Name, count.ToString("N0") },
                    IconUrl = LootItemIconUrl + material.LootId.ToLowerInvariant() + ".png",
                    Tag = material
                };
            }), how);

            Label chestsMaterialLabel = new Label
            {
                Name = nameof(chestsMaterialLabel),
                Text = "Choose a material on the left.",
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Size = new Size(296, 22),
                Font = Theme.RowHeaderFont,
                ForeColor = Theme.TextMuted,
                Margin = new Padding(0, 0, 0, 12)
            };

            ComboBox chestsRecipeComboBox = new PoroComboBox
            {
                Name = nameof(chestsRecipeComboBox),
                AccessibleName = "Recipe",
                Width = 296,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Margin = new Padding(3, 0, 0, 12)
            };
            Theme.StyleComboBox(chestsRecipeComboBox);
            chestsRecipeComboBox.Items.Add("Select recipe");
            chestsRecipeComboBox.SelectedIndex = 0;

            NumericUpDown chestsRepeatNumericUpDown = new NumericUpDown
            {
                Minimum = 0,
                Maximum = 0,
                Name = nameof(chestsRepeatNumericUpDown),
                AccessibleName = "Repeat",
                Width = 90,
                Margin = new Padding(3, 0, 0, 0)
            };
            Theme.StyleNumeric(chestsRepeatNumericUpDown);

            outputPanel.SuspendLayout();
            outputPanel.Controls.Add(chestsMaterialLabel);
            outputPanel.Controls.Add(MakeChestLabel("Recipe"));
            outputPanel.Controls.Add(chestsRecipeComboBox);
            outputPanel.Controls.Add(MakeChestLabel("Repeat"));
            outputPanel.Controls.Add(chestsRepeatNumericUpDown);
            outputPanel.ResumeLayout(true);
        }

        private static Label MakeChestLabel(string text)
        {
            return new Label { Text = text, AutoSize = true, Font = Theme.StatusFont, ForeColor = Theme.TextMuted, Margin = new Padding(0, 0, 0, 3) };
        }

        private string ChestItemName(JsonObject item)
        {
            string name = StringOf(item, "localizedName");
            if (!name.Equals("")) return name;

            string lootId = StringOf(item, "lootId"), lootName = StringOf(item, "lootName"), description = StringOf(item, "itemDesc");
            if (lootName.StartsWith("CHAMPION_TOKEN_"))
                name = StringOf(lootTranslations, "loot_name_" + lootName.ToLower()) + description;
            else if (lootName.EndsWith("MATERIAL_key_fragment"))
                name = StringOf(lootTranslations, "loot_name_" + lootName.ToLower() + "[other]") + description;
            else
                name = StringOf(lootTranslations, "loot_name_" + lootId.ToLower());
            return name.Equals("") ? lootName : name;
        }

        private sealed class Material
        {
            public long Count { get; }
            public string Name { get; }
            public string LootId { get; }

            public Material(long count, string name, string lootId)
            {
                Count = count;
                Name = name;
                LootId = lootId;
            }
        }

        private async void processButton_Click(object sender, EventArgs e)
        {
            if (processingLoot || !EnsureConnected()) return;
            if (currentCategory == LootCategory.None)
            {
                SetStatus("Load a loot category before processing.", StatusKind.Error);
                return;
            }

            string key = currentCategoryKey;
            var category = currentCategory;
            var view = outputPanel;
            // Read and asked about once, up front: exactly what was confirmed is sent.
            var craft = category == LootCategory.Chest ? ConfirmChest() : ConfirmShards();
            if (craft == null || view != outputPanel || currentCategoryKey != key || !EnsureConnected()) return;

            processingLoot = true;
            lootCache = null;
            processButton.Enabled = false;
            bool changed = false;
            try
            {
                changed = await craft();
            }
            catch (Exception ex)
            {
                changed = true;   // some of it may have gone through
                SetStatus("Processing loot failed: " + ex.Message, StatusKind.Error);
            }
            finally
            {
                queuedCrafts.Clear();
                processingLoot = false;
                UpdateLootSummary();
            }

            // Show what is left, unless something else was opened meanwhile.
            if (!changed || outputPanel == null || currentCategoryKey != key || !league.IsConnected) return;
            await ShowCategory(key, category, afterProcessing: true);
        }

        /// <summary>Asks about the ticked shards. Returns what to run then, null when there is nothing to do.</summary>
        private Func<Task<bool>> ConfirmShards()
        {
            if (selectedRecipeLabel == null)
            {
                SetStatus("Select a processing type first.", StatusKind.Error);
                return null;
            }
            var rows = lootGrid.Rows.Where(r => r.Amount > 0).ToList();
            if (rows.Count == 0)
            {
                SetStatus("Nothing is selected.", StatusKind.Error);
                return null;
            }

            string recipeType = RecipeTypeByLabel[selectedRecipeLabel];
            var chosen = rows.Select(r => (r.LootId, r.Amount)).ToList();
            var permanents = rows.Where(r => r.Permanent).ToList();
            long total = rows.Sum(r => r.Amount), permanent = permanents.Sum(r => r.Amount);

            var words = selectedRecipeLabel.Split(new[] { ' ' }, 2);   // "Forge into egg" becomes "Forge 3 into egg"
            string action = words[0] + " " + total.ToString("N0");
            string text = action + (words.Length > 1 ? " " + words[1] : "") +
                          (permanent == 0 ? "" : permanent == total ? " (permanent)" : " (" + permanent.ToString("N0") + " of them permanent)") + "?";
            if (permanent > 0)
                text += "\n\nPermanent: " + string.Join(", ", permanents.Take(12).Select(r => r.Name + (r.Amount > 1 ? " x" + r.Amount : ""))) +
                        (permanents.Count > 12 ? ", ..." : "");
            text += "\n\n" + (recipeType == "UPGRADE" ? "This spends essence and can't be undone." : "This can't be undone.");
            if (!DarkDialog.Confirm(this, "Loot: " + lootChips[currentCategoryKey].Text, text, action, danger: true)) return null;
            return () => CraftLoot(recipeType, chosen);
        }

        /// <summary>True when something was sent to the client.</summary>
        private async Task<bool> CraftLoot(string recipeType, List<(string LootId, long Amount)> chosen)
        {
            SetStatus("Processing...");
            long queued = 0;
            foreach (var (lootId, amount) in chosen)
            {
                object response = await league.Get("/lol-loot/v1/recipes/initial-item/" + lootId);
                if (!(response is JsonArray recipes)) continue;
                foreach (JsonObject recipe in recipes)
                {
                    if (!recipe["type"].Equals(recipeType)) continue;

                    // A recipe can take several at a time; never use up more than was confirmed.
                    long repeat = amount / AmountPerCraft(recipe, lootId);
                    if (repeat == 0) break;
                    string url = "/lol-loot/v1/recipes/" + (string)recipe["recipeName"] + "/craft?repeat=" + repeat;
                    QueueCraft(url, "[\"" + lootId + "\"]");
                    queued += repeat;
                    break;
                }
            }
            if (queued == 0)
            {
                SetStatus("None of these can be processed that way.", StatusKind.Error);
                return false;
            }

            int sent = queuedCrafts.Values.Sum(bodies => bodies.Count);
            ReportProcessed(sent, await SendQueuedCrafts());
            return true;
        }

        private static long AmountPerCraft(JsonObject recipe, string lootId)
        {
            if (!(recipe.TryGetValue("slots", out var value) && value is JsonArray slots)) return 1;
            return Math.Max(1, slots.OfType<JsonObject>()
                .Where(slot => slot.TryGetValue("lootIds", out var ids) && ids is JsonArray list && list.Contains(lootId))
                .Sum(slot => LongOf(slot, "quantity")));
        }

        private void ReportProcessed(int sent, int failed)
        {
            if (failed == 0) SetStatus("Processed.", StatusKind.Success);
            else if (failed == sent) SetStatus("The client refused it - not enough essence or keys?", StatusKind.Error);
            else SetStatus("Processed, but the client refused " + failed + " of " + sent + " - not enough essence or keys?", StatusKind.Error);
        }

        /// <summary>Asks about the chosen recipe. Returns what to run then, null when there is nothing to do.</summary>
        private Func<Task<bool>> ConfirmChest()
        {
            if (chestTable.Chosen == null)
            {
                SetStatus("Select a material before processing.", StatusKind.Error);
                return null;
            }
            var chestsRecipeComboBox = (ComboBox)outputPanel.Controls["chestsRecipeComboBox"];
            if (chestsRecipeComboBox.SelectedIndex <= 0)
            {
                SetStatus("Select a recipe before processing.", StatusKind.Error);
                return null;
            }
            var chestsRepeatNumericUpDown = (NumericUpDown)outputPanel.Controls["chestsRepeatNumericUpDown"];
            if (chestsRepeatNumericUpDown.Value <= 0)
            {
                SetStatus("Repeat at least once.", StatusKind.Error);
                return null;
            }

            var (recipeName, recipe) = chestRecipes[chestsRecipeComboBox.SelectedIndex - 1];
            long repeat = (long)chestsRepeatNumericUpDown.Value;
            var lootIds = new List<string>();
            var usedUp = new List<string>();
            foreach (JsonObject slot in (JsonArray)recipe["slots"])
            {
                var slotLootIds = ((JsonArray)slot["lootIds"]).Cast<string>().ToList();
                if (slotLootIds.Count == 0) slotLootIds.Add("MATERIAL_key");
                lootIds.AddRange(slotLootIds);
                string amount = (Math.Max(1, LongOf(slot, "quantity")) * repeat).ToString("N0");
                usedUp.AddRange(slotLootIds.Select(id => amount + " x " + OwnedLootName(id)));
            }
            string body = "[" + string.Join(",", lootIds.Select(id => "\"" + id + "\"")) + "]";

            string url = "/lol-loot/v1/recipes/" + recipe["recipeName"] + "/craft?repeat=" + repeat;
            string text = (recipeName.Length > 0 ? recipeName : "Process") + " (" + repeat.ToString("N0") + (repeat == 1 ? " time" : " times") + ")?" +
                          "\n\nUses up: " + string.Join(", ", usedUp) + "\n\nThis can't be undone.";
            if (!DarkDialog.Confirm(this, "Loot: " + lootChips[currentCategoryKey].Text, text, "Process " + repeat.ToString("N0"), danger: true)) return null;
            return () => CraftFromChest(url, body);
        }

        private string OwnedLootName(string lootId)
        {
            var item = lootByCategory.Values.SelectMany(items => items).FirstOrDefault(i => StringOf(i, "lootId") == lootId);
            return item == null ? lootId : ChestItemName(item);
        }

        /// <summary>True when something was sent to the client.</summary>
        private async Task<bool> CraftFromChest(string url, string body)
        {
            SetStatus("Processing...");
            var (status, _) = await league.Request("POST", url, body);
            ReportProcessed(1, status >= 200 && status < 300 ? 0 : 1);
            return true;
        }

        private async void OnChestMaterialChanged(RowTable.Row chosen)
        {
            if (outputPanel == null || chosen.Tag is not Material material) return;

            var chestsMaterialLabel = (Label)outputPanel.Controls["chestsMaterialLabel"];
            chestsMaterialLabel.Text = material.Name;
            chestsMaterialLabel.ForeColor = Theme.TextPrimary;
            var chestsRepeatNumericUpDown = (NumericUpDown)outputPanel.Controls["chestsRepeatNumericUpDown"];
            chestsRepeatNumericUpDown.Maximum = material.Count;
            chestsRepeatNumericUpDown.Value = material.Count;

            // Emptied at once, so a recipe of the previous material can't be used on this one.
            var chestsRecipeComboBox = (ComboBox)outputPanel.Controls["chestsRecipeComboBox"];
            chestsRecipeComboBox.Items.Clear();
            chestsRecipeComboBox.Items.Add("Loading recipes...");
            chestsRecipeComboBox.SelectedIndex = 0;

            JsonArray recipes = null;
            try
            {
                object response = await league.Get("/lol-loot/v1/recipes/initial-item/" + material.LootId);
                recipes = response as JsonArray;
            }
            catch (Exception ex)
            {
                SetStatus("Loading the recipes failed: " + ex.Message, StatusKind.Error);
            }
            if (chestsRecipeComboBox.IsDisposed || chestTable.IsDisposed || !chosen.Checked) return;

            chestRecipes = new List<Tuple<string, JsonObject>>();
            if (recipes != null)
            {
                foreach (JsonObject recipe in recipes)
                {
                    string recipeName = StringOf(recipe, "contextMenuText");
                    if (recipeName.Equals("")) recipeName = StringOf(recipe, "description");
                    chestRecipes.Add(Tuple.Create(recipeName, recipe));
                }
            }
            chestRecipes = chestRecipes.OrderBy(r => r.Item1).ToList();

            chestsRecipeComboBox.Items.Clear();
            chestsRecipeComboBox.Items.Add(chestRecipes.Count == 0 ? "No recipes" : "Select recipe (" + chestRecipes.Count + " found)");
            foreach (var recipe in chestRecipes)
                chestsRecipeComboBox.Items.Add(recipe.Item1);
            chestsRecipeComboBox.SelectedIndex = 0;
        }

        private async Task LoadTranslationsFromCommunityDragon()
        {
            // Some loot entries come back from the LCU without a localized name;
            // CommunityDragon hosts the client's translation table. Without it
            // the raw names are shown.
            if (lootTranslations != null) return;
            try
            {
                lootTranslations = await Task.Run(() =>
                {
                    using (var wc = new WebClient { Encoding = System.Text.Encoding.UTF8 })
                    {
                        var json = wc.DownloadString("https://raw.communitydragon.org/latest/plugins/rcp-fe-lol-loot/global/en_us/trans.json");
                        return (JsonObject)SimpleJson.DeserializeObject(json);
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Write("loot: loading the names failed: " + ex.Message);
            }
        }

        private void QueueCraft(string url, string body)
        {
            if (!queuedCrafts.TryGetValue(url, out var bodies))
            {
                bodies = new List<string>();
                queuedCrafts.Add(url, bodies);
            }
            bodies.Add(body);
        }

        /// <summary>Sends everything queued; returns how many the client refused.</summary>
        private async Task<int> SendQueuedCrafts()
        {
            int failed = 0;
            foreach (var craft in queuedCrafts)
            {
                foreach (string body in craft.Value)
                {
                    var (status, _) = await league.Request("POST", craft.Key, body);
                    if (status < 200 || status >= 300) failed++;
                }
            }
            queuedCrafts.Clear();
            return failed;
        }
    }

    /// <summary>
    /// The shards of a category in columns, with how many of each to use. A
    /// click switches a shard between all and none; stacks get minus and plus,
    /// and the focused cell also takes +, - and typed numbers.
    /// </summary>
    sealed class LootGrid : PaintedGrid
    {
        public sealed class Row
        {
            public string LootId, Name, Detail, IconUrl;
            public long Count, Amount;
            public bool Permanent;
            internal int Index;
            internal double Tick;            // the check mark's fade
            internal Anim.Handle Fade;
            internal bool IconMissing;
        }

        private const int CheckSize = 16, IconSize = 34, StepWidth = 26, StepperWidth = StepWidth * 2 + 48;
        private readonly LazyImages icons;
        private List<Row> rows = new List<Row>();
        private int hotStep;                 // -1 minus, 1 plus, of the hovered cell
        private string typed = "";
        private int typedAt;

        public event Action AmountsChanged;
        public IReadOnlyList<Row> Rows => rows;

        public LootGrid()
        {
            MinCellWidth = 270;
            AccessibleName = "Loot";
            icons = new LazyImages(this, () =>
            {
                foreach (var row in rows.Where(r => r.IconMissing)) RefreshCell(row.Index);
            });
        }

        public void SetRows(List<Row> items, Refill how)
        {
            rows = items;
            hotStep = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].Index = i;
                rows[i].Tick = rows[i].Amount > 0 ? 1 : 0;
                if (i < 60) icons.Get(rows[i].IconUrl, IconSize, IconSize);   // before the first painting
            }
            ResetCells(rows.Count, how);
        }

        public void SetAll(bool use)
        {
            foreach (var row in rows)
            {
                row.Fade?.Cancel();
                row.Amount = use ? row.Count : 0;
                row.Tick = use ? 1 : 0;
            }
            DropFaces();
            Invalidate();
            AmountsChanged?.Invoke();
        }

        private void SetAmount(Row row, long amount)
        {
            amount = Math.Max(0, Math.Min(row.Count, amount));
            if (amount == row.Amount) return;
            row.Amount = amount;
            RefreshCell(row.Index);
            row.Fade?.Cancel();
            double from = row.Tick, to = amount > 0 ? 1 : 0;
            if (from != to)
                row.Fade = Anim.Run(this, Theme.MotionFast, t =>
                {
                    row.Tick = from + (to - from) * t;
                    if (row.Index < rows.Count && rows[row.Index] == row) RefreshCell(row.Index);
                });
            AmountsChanged?.Invoke();
        }

        protected override int CellHeightFor(int width) => 50;
        protected override string TextOf(int index) => rows[index].Name + ", using " + rows[index].Amount + " of " + rows[index].Count;

        /// <summary>-1 for minus, 1 for plus, 0 elsewhere (x inside the cell).</summary>
        private int StepAt(Row row, int x)
        {
            int left = CellBounds(row.Index).Width - 6 - StepperWidth;
            if (row.Count < 2 || x < left) return 0;
            return x < left + StepWidth ? -1 : x >= left + StepperWidth - StepWidth ? 1 : 0;
        }

        protected override void PaintCell(Graphics g, int index, Rectangle bounds, double glow)
        {
            var row = rows[index];
            var fill = Theme.Mix(Theme.Mix(Theme.SurfaceAlt, Theme.Surface, row.Tick), Theme.SurfaceHover, glow * 0.8);
            Draw.Box(g, bounds, Theme.Cut, fill, Color.Empty);
            PaintCheck(g, new Rectangle(bounds.X + 10, bounds.Y + (bounds.Height - CheckSize) / 2, CheckSize, CheckSize), row.Tick, glow);

            var box = new Rectangle(bounds.X + 36, bounds.Y + (bounds.Height - IconSize) / 2, IconSize, IconSize);
            var icon = icons.Get(row.IconUrl, IconSize, IconSize);
            row.IconMissing = icon == null && row.IconUrl != null;
            if (icon != null) PaintPicture(g, icon, box, 5, IconCrop);
            else Draw.Box(g, box, 5, Theme.Canvas, Color.Empty);
            if (row.Tick < 1)   // left out: the picture steps back
                Draw.Box(g, box, 5, Color.FromArgb((int)((1 - row.Tick) * 110), Theme.SurfaceAlt), Color.Empty);

            bool stack = row.Count > 1;
            int right = bounds.Right - (stack ? StepperWidth + 12 : 10);
            var text = Rectangle.FromLTRB(box.Right + 10, bounds.Y + 6, right, bounds.Y + 26);
            Draw.Text(g, row.Name, Theme.CardStrongFont, text, Theme.Mix(Theme.TextMuted, Theme.TextPrimary, row.Tick));
            Draw.Text(g, row.Detail, Theme.CardFont, new Rectangle(text.X, bounds.Y + 25, text.Width, 18), Theme.TextMuted);
            if (stack) PaintStepper(g, row, new Rectangle(bounds.Right - 6 - StepperWidth, bounds.Y + 12, StepperWidth, bounds.Height - 24), index == Hovered ? hotStep : 0);
        }

        private static void PaintStepper(Graphics g, Row row, Rectangle area, int hot)
        {
            Draw.Box(g, area, 5, Theme.Canvas, Color.Empty);
            for (int side = -1; side <= 1; side += 2)
            {
                var half = new Rectangle(side < 0 ? area.X : area.Right - StepWidth, area.Y, StepWidth, area.Height);
                bool possible = side < 0 ? row.Amount > 0 : row.Amount < row.Count;
                if (hot == side && possible) Draw.Box(g, half, 5, Theme.SurfacePressed, Color.Empty);
                int cx = half.X + half.Width / 2, cy = half.Y + half.Height / 2;
                using (var pen = new Pen(possible ? Theme.TextPrimary : Theme.Hairline, 2))
                {
                    g.DrawLine(pen, cx - 4, cy, cx + 4, cy);
                    if (side > 0) g.DrawLine(pen, cx, cy - 4, cx, cy + 4);
                }
            }
            Draw.Text(g, row.Amount + " / " + row.Count, Theme.CardStrongFont, new Rectangle(area.X + StepWidth, area.Y, area.Width - StepWidth * 2, area.Height),
                      row.Amount > 0 ? Theme.TextPrimary : Theme.TextMuted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void CellMouseMove(int index, Point at)
        {
            int step = StepAt(rows[index], at.X);
            if (step == hotStep) return;
            hotStep = step;
            InvalidateCell(index);
        }

        protected override void CellChosen(int index, Point? at)
        {
            var row = rows[index];
            int step = at == null ? 0 : StepAt(row, at.Value.X);
            if (step != 0) SetAmount(row, row.Amount + step);
            else SetAmount(row, row.Amount > 0 ? 0 : row.Count);
        }

        protected override bool CellKey(int index, KeyEventArgs e)
        {
            var row = rows[index];
            if (e.KeyCode == Keys.Add || e.KeyCode == Keys.Oemplus) { SetAmount(row, row.Amount + 1); return true; }
            if (e.KeyCode == Keys.Subtract || e.KeyCode == Keys.OemMinus) { SetAmount(row, row.Amount - 1); return true; }

            int digit = e.KeyCode >= Keys.D0 && e.KeyCode <= Keys.D9 ? e.KeyCode - Keys.D0
                      : e.KeyCode >= Keys.NumPad0 && e.KeyCode <= Keys.NumPad9 ? e.KeyCode - Keys.NumPad0 : -1;
            if (digit < 0 || e.Control) return false;
            int now = Environment.TickCount;
            typed = now - typedAt < 1200 && typed.Length < 7 ? typed + digit : digit.ToString();   // digits typed in a row form one number
            typedAt = now;
            SetAmount(row, long.Parse(typed));
            return true;
        }
    }
}
