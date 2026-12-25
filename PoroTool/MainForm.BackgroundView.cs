using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Profile background view: a searchable grid of champions, then their
    /// skin splashes; clicking a splash makes it the profile background.
    /// Thumbnails stream in from Data Dragon while the grid stays responsive.
    /// </summary>
    public partial class MainForm
    {
        private TileGrid backgroundGrid;
        private TextBox backgroundSearchBox;
        private Button backgroundBackButton;
        private Label backgroundTitleLabel;
        private BarPanel backgroundBar;
        private System.Windows.Forms.Timer backgroundSearchTimer;

        // As large as the tiles get, so they are only ever scaled down.
        private const int ChampionPicture = 112;
        private static readonly Size SplashPicture = new Size(320, 189);

        private string backgroundVersion;
        private List<DataDragon.ChampionEntry> backgroundChampions;
        private DataDragon.ChampionEntry backgroundSelectedChampion; // null while picking a champion
        private CancellationTokenSource backgroundGridCts;
        private int backgroundRequest;       // goes up with every grid asked for; an older one that arrives late is dropped

        private void BuildBackgroundView(Panel panel)
        {
            backgroundSelectedChampion = null;
            backgroundChampions = null;

            backgroundGrid = new TileGrid { Dock = DockStyle.Fill, AccessibleName = "Champions and skins", TabIndex = 1, Message = "Loading champions..." };
            backgroundGrid.TileClicked += tile => ((Action)tile.Tag)();

            var search = new SearchField("Search...", 220);
            backgroundSearchBox = search.Box;
            backgroundSearchBox.TextChanged += (s, e) =>
            {
                backgroundSearchTimer.Stop();
                backgroundSearchTimer.Start();
            };

            backgroundBackButton = new PoroButton { Text = "All champions", Size = new Size(116, 30) };
            Theme.StyleButton(backgroundBackButton);
            backgroundBackButton.Click += (s, e) =>
            {
                ClearBackgroundSearchSilently();
                backgroundGrid.Focus();      // the button goes away; keep the keyboard in the view
                ShowChampionGrid("", Refill.Arrive);
            };

            backgroundTitleLabel = BarPanel.Note();
            backgroundTitleLabel.Font = Theme.RowHeaderFont;
            backgroundTitleLabel.ForeColor = Theme.TextPrimary;

            backgroundBar = new BarPanel(DockStyle.Top) { TabIndex = 0 };
            backgroundBar.AddLeft(search, backgroundBackButton).SetFill(backgroundTitleLabel);
            ShowBackgroundTitle(null);

            if (backgroundSearchTimer == null)
            {
                backgroundSearchTimer = new System.Windows.Forms.Timer { Interval = 250 };
                backgroundSearchTimer.Tick += (s, e) =>
                {
                    backgroundSearchTimer.Stop();
                    if (backgroundGrid == null || backgroundGrid.IsDisposed) return;

                    if (backgroundSelectedChampion == null) ShowChampionGrid(backgroundSearchBox.Text, Refill.Swap);
                    else ShowSkinGrid(backgroundSelectedChampion, backgroundSearchBox.Text, Refill.Swap);
                };
            }

            panel.Controls.Add(backgroundGrid);
            panel.Controls.Add(backgroundBar);

            InitBackgroundView(viewCts.Token);
        }

        private void ShowBackgroundTitle(DataDragon.ChampionEntry champion)
        {
            backgroundBar.SetShown(backgroundBackButton, champion != null);
            backgroundTitleLabel.Text = champion == null ? "Pick a champion, then a skin" : champion.Name + " - pick a skin";
        }

        private async void InitBackgroundView(CancellationToken token)
        {
            SetStatus("Loading champions from Data Dragon...");
            try
            {
                // On a worker: a first web request can spend a while looking for a proxy before it even starts.
                (backgroundVersion, backgroundChampions) = await Task.Run(async () =>
                    (await DataDragon.GetVersionAsync().ConfigureAwait(false), await DataDragon.GetChampionsAsync().ConfigureAwait(false)));
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || backgroundGrid.IsDisposed) return;
                backgroundGrid.Message = "Couldn't load the champions.";
                SetStatus("Loading champion data failed: " + ex.Message, StatusKind.Error);
                return;
            }

            if (token.IsCancellationRequested || backgroundGrid.IsDisposed) return;
            ShowChampionGrid(backgroundSearchBox.Text, Refill.Arrive);
            SetStatus("The skin you pick becomes your profile background.");
        }

        private CancellationToken NewBackgroundGridToken()
        {
            backgroundGridCts?.Cancel();
            backgroundGridCts = CancellationTokenSource.CreateLinkedTokenSource(viewCts.Token);
            return backgroundGridCts.Token;
        }

        private void ClearBackgroundSearchSilently()
        {
            backgroundSearchBox.Text = "";
            backgroundSearchTimer.Stop();
        }

        private void SetBackgroundTiles(List<TileGrid.Tile> tiles, int minTileWidth, Size picture, Refill how, bool keepSplashes = false)
        {
            backgroundGrid.SetTiles(tiles, minTileWidth, picture, how);
            // Safe now: no tile shows an old splash any more and the grid
            // token is cancelled, so late loads won't touch freed images.
            if (!keepSplashes) ImageCache.ClearSplashCache();
        }

        /// <summary>A tile that has its picture from the start when it is in memory, so a search doesn't blank what was on screen.</summary>
        private static TileGrid.Tile MakeTile(string caption, Action clicked, Image picture)
        {
            return new TileGrid.Tile { Caption = caption, Tag = clicked, Image = picture, Cover = picture == null ? 1 : 0 };
        }

        private void ShowChampionGrid(string filter, Refill how)
        {
            if (backgroundChampions == null) return;

            backgroundRequest++;
            backgroundSelectedChampion = null;
            ShowBackgroundTitle(null);

            var token = NewBackgroundGridToken();
            filter = filter.Trim();

            var tiles = new List<TileGrid.Tile>();
            var loads = new List<Action>();
            foreach (var champion in backgroundChampions)
            {
                // Alias matters too: Wukong's alias is MonkeyKing.
                if (filter.Length > 0 &&
                    champion.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    champion.Alias.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                var captured = champion;
                string url = DataDragon.ChampionIconUrl(backgroundVersion, champion.Alias);
                var tile = MakeTile(champion.Name, () => OpenSkinGrid(captured), ImageCache.PeekIcon(url, ChampionPicture, ChampionPicture));
                tiles.Add(tile);
                if (tile.Image == null) loads.Add(() => LoadTileImage(tile, url, ChampionPicture, ChampionPicture, splash: false, token));
            }

            backgroundGrid.Message = "No champion matches the search.";
            SetBackgroundTiles(tiles, 100, new Size(ChampionPicture, ChampionPicture), how);

            foreach (var load in loads) load();
        }

        private void OpenSkinGrid(DataDragon.ChampionEntry champion)
        {
            ClearBackgroundSearchSilently();
            ShowSkinGrid(champion, "", Refill.Arrive);
        }

        private async void ShowSkinGrid(DataDragon.ChampionEntry champion, string filter, Refill how)
        {
            int request = ++backgroundRequest;
            var grid = backgroundGrid;
            bool sameChampion = champion == backgroundSelectedChampion;
            backgroundSelectedChampion = champion;
            ShowBackgroundTitle(champion);

            List<DataDragon.SkinEntry> skins;
            try
            {
                var loading = Task.Run(() => DataDragon.GetSkinsAsync(champion));
                // Known skins are there at once; only a real wait clears the grid.
                if (how == Refill.Arrive && await Task.WhenAny(loading, Task.Delay(120)) != loading && request == backgroundRequest && !grid.IsDisposed)
                {
                    NewBackgroundGridToken();
                    SetBackgroundTiles(new List<TileGrid.Tile>(), 230, SplashPicture, Refill.Swap);
                    grid.Message = "Loading skins...";
                }
                skins = await loading;
            }
            catch (Exception ex)
            {
                if (request != backgroundRequest || grid.IsDisposed) return;
                NewBackgroundGridToken();
                SetBackgroundTiles(new List<TileGrid.Tile>(), 230, SplashPicture, Refill.Swap);
                grid.Message = "Couldn't load the skins.";
                SetStatus("Loading skins failed: " + ex.Message, StatusKind.Error);
                return;
            }

            if (request != backgroundRequest || grid != backgroundGrid || grid.IsDisposed) return;

            var token = NewBackgroundGridToken();
            filter = filter.Trim();

            var tiles = new List<TileGrid.Tile>();
            var loads = new List<Action>();
            foreach (var skin in skins)
            {
                if (filter.Length > 0 && skin.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                var captured = skin;
                string url = DataDragon.SplashUrl(champion.Alias, skin.Num);
                var tile = MakeTile(skin.Name, () => SetProfileBackground(captured), ImageCache.PeekSplash(url, SplashPicture.Width, SplashPicture.Height));
                tiles.Add(tile);
                if (tile.Image == null) loads.Add(() => LoadTileImage(tile, url, SplashPicture.Width, SplashPicture.Height, splash: true, token));
            }

            grid.Message = "No skin matches the search.";
            SetBackgroundTiles(tiles, 230, SplashPicture, how, sameChampion);

            foreach (var load in loads) load();
        }

        private async void LoadTileImage(TileGrid.Tile tile, string url, int width, int height, bool splash, CancellationToken token)
        {
            Image image;
            try
            {
                image = splash
                    ? await ImageCache.GetSplashAsync(url, width, height, token)
                    : await ImageCache.GetIconAsync(url, width, height, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var grid = backgroundGrid;
            if (image == null || token.IsCancellationRequested || grid == null || grid.IsDisposed) return;
            grid.SetImage(tile, image);
        }

        private async void SetProfileBackground(DataDragon.SkinEntry skin)
        {
            if (!EnsureConnected()) return;

            var body = new JsonObject { ["key"] = "backgroundSkinId", ["value"] = skin.Id };
            string json = SimpleJson.SerializeObject(body);

            try
            {
                var (status, _) = await league.Request("POST", "/lol-summoner/v1/current-summoner/summoner-profile/", json);
                // Some client builds want PUT for this endpoint.
                if (status == 405)
                    (status, _) = await league.Put("/lol-summoner/v1/current-summoner/summoner-profile/", json);

                if (status >= 200 && status < 300)
                    SetStatus("Profile background set to " + skin.Name + ".", StatusKind.Success);
                else
                    SetStatus("Setting the background failed (HTTP " + status + ").", StatusKind.Error);
            }
            catch (Exception ex)
            {
                SetStatus("Setting the background failed: " + ex.Message, StatusKind.Error);
            }
        }
    }
}
