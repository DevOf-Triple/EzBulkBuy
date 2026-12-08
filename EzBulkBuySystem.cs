using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Terraria;
using Terraria.Audio;
using Terraria.GameContent;
using Terraria.GameContent.UI.Elements;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace EzBulkBuy;

// ================= ЛОГИКА =================
public class EzBulkBuySystem : ModSystem {
    const bool Debug = true;

    internal static Item Selected;
    internal static long Price;
    internal static long BasePrice;
    internal static int Amount = 1;
    internal static bool Editing;
    internal static string EditBuffer = "";
    internal static string Alert = "";
    internal static int AlertTimer;
    internal static Vector2 Pos = new Vector2(20f, 500f);

    public static ModKeybind SelectKey;
    internal static BulkPanel Panel;
    internal static UserInterface UI;
    internal static bool Visible;

    static int _selCooldown;
    static int _lastShop = -1;
    static float _mult = 1f;
    static string _multSrc = "base";
    static bool _prevLeft;

    static readonly HashSet<int> _stock = new HashSet<int>();
    static readonly Dictionary<int, long> _prices = new Dictionary<int, long>();

    internal static EzBulkBuyConfig Cfg => ModContent.GetInstance<EzBulkBuyConfig>();
    static string PosFile => Path.Combine(Main.SavePath, "EzBulkBuy_panel.txt");

    static bool ShiftDown => Main.keyState.IsKeyDown(Keys.LeftShift) || Main.keyState.IsKeyDown(Keys.RightShift);

    internal static bool ShopOpen =>
        Main.npcShop >= 0 && Main.LocalPlayer != null &&
        Main.LocalPlayer.talkNPC >= 0 && Main.playerInventory;

    public override void Load() {
        if (Main.dedServ) return;
        SelectKey = KeybindLoader.RegisterKeybind(Mod, "SelectItem", "B");
        try {
            if (File.Exists(PosFile)) {
                var p = File.ReadAllText(PosFile).Split(',');
                Pos = new Vector2(float.Parse(p[0]), float.Parse(p[1]));
            }
        }
        catch { }
        Panel = new BulkPanel();
        Panel.Activate();
        UI = new UserInterface();
    }

    public override void Unload() {
        SelectKey = null;
        Panel = null;
        UI = null;
        Selected = null;
        _stock.Clear();
        _prices.Clear();
    }

    public override void OnWorldUnload() {
        Selected = null;
        Amount = 1;
        Editing = false;
        Alert = "";
        AlertTimer = 0;
        Visible = false;
        _lastShop = -1;
        _stock.Clear();
        _prices.Clear();
        if (UI != null) UI.SetState(null);
    }

    public override void UpdateUI(GameTime gameTime) {
        if (Main.gameMenu || Main.LocalPlayer == null) { Visible = false; return; }

        bool open = ShopOpen;
        TrackShop(open);
        if (_selCooldown > 0) _selCooldown--;

        if (!open) { Selected = null; Editing = false; }

        // Выбор товара — ЗДЕСЬ, а не в слое. В слое HoverItem ещё не готов.
        TryShiftSelect();
        if (SelectKey != null && SelectKey.JustPressed) TryGrabHovered();

        bool want = Selected != null && open;
        if (want != Visible) {
            Visible = want;
            if (want) { Panel.Rebuild(); UI.SetState(Panel); }
            else UI.SetState(null);
        }

        if (AlertTimer > 0) AlertTimer--;
        if (Visible) { HandleTyping(); UI.Update(gameTime); }
    }

    public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers) {
        // Глушилка клика прямо перед ванильным инвентарём
        int inv = layers.FindIndex(l => l.Name == "Vanilla: Inventory");
        if (inv >= 0) {
            layers.Insert(inv, new LegacyGameInterfaceLayer("EzBulkBuy: ShiftGuard", () => {
                SuppressShiftClick();
                return true;
            }, InterfaceScaleType.UI));
        }

        int idx = layers.FindIndex(l => l.Name == "Vanilla: Mouse Text");
        if (idx < 0) return;
        layers.Insert(idx, new LegacyGameInterfaceLayer("EzBulkBuy: Panel", () => {
            if (Debug && ShiftDown && ShopOpen) DrawDebug();
            if (Visible && Selected != null) UI.Draw(Main.spriteBatch, new GameTime());
            return true;
        }, InterfaceScaleType.UI));
    }

    // Только глушим. Выбором занимается UpdateUI.
    static void SuppressShiftClick() {
        if (!ShopOpen || !ShiftDown) return;
        if (Panel != null && Panel.RootHovered) return;
        Main.mouseLeft = false;
        Main.mouseLeftRelease = false;
    }

    // Край клика берём из ЖЕЛЕЗА: наш глушитель обнуляет Main.mouseLeft,
    // и в UpdateUI он всегда false. Raw-состояние мыши нам не подделать.
    static void TryShiftSelect() {
        bool left = Mouse.GetState().LeftButton == ButtonState.Pressed;
        bool justPressed = left && !_prevLeft;
        _prevLeft = left;

        if (!justPressed || !ShiftDown || !ShopOpen) return;
        TryGrabHovered();
    }

    static void TrackShop(bool open) {
        if (!open) {
            _lastShop = -1;
            _stock.Clear();
            _prices.Clear();
            return;
        }
        if (Main.npcShop == _lastShop) return;
        _lastShop = Main.npcShop;
        _stock.Clear();
        _prices.Clear();
        Item[] items = Main.instance.shop[Main.npcShop].item;
        for (int i = 0; i < items.Length; i++) {
            if (items[i] == null || items[i].IsAir) continue;
            int t = items[i].type;
            if (_stock.Contains(t)) continue;
            _stock.Add(t);
            _prices[t] = items[i].shopCustomPrice ?? items[i].value;
        }
    }

    static void ResolveMultiplier() {
        _mult = 1f;
        _multSrc = "base";
        try {
            NPC npc = Main.npc[Main.LocalPlayer.talkNPC];

            var f = typeof(Main).GetField("ShopHelper", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
            object helper = f != null ? f.GetValue(null) : null;
            if (helper != null) {
                MethodInfo mi = helper.GetType().GetMethod("GetShoppingSettings");
                if (mi != null) {
                    object s = mi.Invoke(helper, new object[] { Main.LocalPlayer, npc });
                    if (s != null) {
                        var fi = s.GetType().GetField("PriceAdjustment");
                        if (fi != null) { _mult = Convert.ToSingle(fi.GetValue(s)); _multSrc = "ShopHelper"; }
                        else {
                            var pi = s.GetType().GetProperty("PriceAdjustment");
                            if (pi != null) { _mult = Convert.ToSingle(pi.GetValue(s)); _multSrc = "ShopHelper"; }
                        }
                    }
                }
            }

            if (_multSrc == "base") {
                var hf = typeof(NPC).GetField("happiness");
                if (hf != null) { _mult = Convert.ToSingle(hf.GetValue(npc)); _multSrc = "happiness"; }
            }
        }
        catch { }
        if (_mult <= 0f) { _mult = 1f; _multSrc = "base"; }
    }

    static void DrawDebug() {
        string hov = Main.HoverItem == null ? "null" : (Main.HoverItem.IsAir ? "air" : Main.HoverItem.Name);
        bool ok = Main.HoverItem != null && _stock.Contains(Main.HoverItem.type);
        string s = "EzBulk | stock=" + _stock.Count + " hover=" + hov + " inStock=" + ok
                 + " base=" + BasePrice + " mult=" + _mult.ToString("F3") + " (" + _multSrc + ")"
                 + " price=" + Price;
        Utils.DrawBorderString(Main.spriteBatch, s, new Vector2(20f, Main.screenHeight / Main.UIScale - 70f), Color.Yellow, 0.65f);
    }

    static bool TryGrabHovered() {
        if (!ShopOpen) return false;
        Item hover = Main.HoverItem;
        if (hover == null || hover.IsAir) return false;
        if (!_stock.Contains(hover.type)) return false;

        ResolveMultiplier();
        Selected = hover.Clone();
        Selected.stack = 1;
        BasePrice = _prices.TryGetValue(hover.type, out long pr) ? pr : (hover.shopCustomPrice ?? hover.value);
        Price = (long)Math.Round(BasePrice * _mult);
        if (Price < 0) Price = 0;
        Amount = 1;
        Editing = false;
        EditBuffer = "";
        return true;
    }

    static void HandleTyping() {
        if (!Editing) return;
        PlayerInput.WritingText = true;
        var ks = Main.keyState;
        var old = Main.oldKeyState;
        bool Pressed(Keys k) => ks.IsKeyDown(k) && old.IsKeyUp(k);

        for (int i = 0; i <= 9; i++) {
            if ((Pressed(Keys.D0 + i) || Pressed(Keys.NumPad0 + i)) && EditBuffer.Length < 9)
                EditBuffer += i.ToString();
        }

        if (Pressed(Keys.Back) && EditBuffer.Length > 0)
            EditBuffer = EditBuffer.Substring(0, EditBuffer.Length - 1);

        if (Pressed(Keys.Enter)) {
            if (int.TryParse(EditBuffer, out int v)) Amount = Math.Clamp(v, 1, Math.Max(1, MaxBuyable()));
            Editing = false;
            EditBuffer = "";
            PlayerInput.WritingText = false;
        }
        else if (Pressed(Keys.Escape)) {
            Editing = false;
            EditBuffer = "";
            PlayerInput.WritingText = false;
        }
    }

    internal static long TotalMoney(Player p) {
        long s = Utils.CoinsCount(out _, p.inventory);
        s += Utils.CoinsCount(out _, p.bank.item);
        s += Utils.CoinsCount(out _, p.bank2.item);
        s += Utils.CoinsCount(out _, p.bank3.item);
        s += Utils.CoinsCount(out _, p.bank4.item);
        return s;
    }

    internal static long UnitPrice => Price;

    internal static int MaxBuyable() {
        if (Selected == null) return 0;
        long byMoney = Price > 0 ? TotalMoney(Main.LocalPlayer) / Price : int.MaxValue;
        return (int)Math.Min(Math.Min(Selected.maxStack, byMoney), int.MaxValue);
    }

    internal static int CapacityFor(Player p, int type) {
        Item probe = new Item();
        probe.SetDefaults(type);
        int max = probe.maxStack;
        int cap = 0;
        for (int i = 0; i < 50; i++) {
            Item it = p.inventory[i];
            if (it == null || it.IsAir) cap += max;
            else if (it.type == type && it.stack < max) cap += max - it.stack;
        }
        return cap;
    }

    // Флаг buy НЕ ставим: он обещает полный возврат в тултипе, но платит по обычной формуле.
    // Купленные через мод предметы продаются как обычные — это осознанное ограничение.
    static void GiveItems(Player p, int type, int amount) {
        for (int i = 0; i < 50 && amount > 0; i++) {
            Item it = p.inventory[i];
            if (it == null || it.IsAir || it.type != type) continue;
            int max = it.maxStack;
            if (it.stack >= max) continue;
            int add = Math.Min(amount, max - it.stack);
            it.stack += add;
            amount -= add;
        }
        for (int i = 0; i < 50 && amount > 0; i++) {
            Item it = p.inventory[i];
            if (it != null && !it.IsAir) continue;
            Item ni = new Item();
            ni.SetDefaults(type);
            int add = Math.Min(amount, ni.maxStack);
            ni.stack = add;
            p.inventory[i] = ni;
            amount -= add;
        }
    }

    internal static void DoBuy() {
        if (Selected == null) return;
        if (Main.netMode != NetmodeID.SinglePlayer) { SetAlert("Пока только одиночная игра"); return; }
        var p = Main.LocalPlayer;
        int max = MaxBuyable();
        if (max < 1) { SetAlert("Не хватает денег!"); return; }
        Amount = Math.Clamp(Amount, 1, max);

        if (CapacityFor(p, Selected.type) < Amount) { SetAlert("Не хватает места в инвентаре!"); return; }

        long cost = Price * Amount;
        if (!p.BuyItem(cost)) { SetAlert("Не хватает денег!"); return; }

        GiveItems(p, Selected.type, Amount);
        SoundEngine.PlaySound(SoundID.Item37);
        Amount = Math.Clamp(Amount, 1, Math.Max(1, MaxBuyable()));
    }

    internal static void SetAlert(string s) { Alert = s; AlertTimer = 120; }

    internal static void AddStep(int s) {
        int e = Amount == 1 ? 0 : Amount;
        Amount = Math.Clamp(e + s, 1, Math.Max(1, MaxBuyable()));
    }

    internal static void SubStep(int s) {
        int e = Amount == 1 ? 0 : Amount;
        Amount = Math.Clamp(e - s, 1, Math.Max(1, MaxBuyable()));
    }

    internal static void SavePos() {
        try { File.WriteAllText(PosFile, Pos.X + "," + Pos.Y); }
        catch { }
    }
}

// ================= КНОПКА =================
internal class EzButton : UIPanel {
    string _text;
    readonly float _scale;

    internal EzButton(string text, float scale = 0.9f) {
        _text = text;
        _scale = scale;
        SetPadding(0);
        Width.Pixels = 64;
        Height.Pixels = 30;
    }

    internal void SetText(string t) { _text = t; }

    protected override void DrawSelf(SpriteBatch sb) {
        BackgroundColor = IsMouseHovering ? new Color(95, 115, 200) : new Color(63, 82, 151) * 0.7f;
        base.DrawSelf(sb);
        var d = GetDimensions();
        var font = FontAssets.ItemStack.Value;
        Vector2 size = font.MeasureString(_text) * _scale;
        Vector2 pos = new Vector2(d.X + (d.Width - size.X) / 2f, d.Y + (d.Height - size.Y) / 2f);
        Utils.DrawBorderString(sb, _text, pos, Color.White, _scale);
    }
}

// ================= ПАНЕЛЬ =================
internal class BulkPanel : UIState {
    UIPanel _root, _statsPanel;
    EzButton _header, _close, _buy, _input;
    UIText _alert;
    StatsElement _stats;
    bool _drag, _statsShown;
    Vector2 _dragOff, _lastPos;
    int _hold;

    internal bool RootHovered => _root != null && _root.IsMouseHovering;

    internal void Rebuild() {
        RemoveAllChildren();
        var cfg = EzBulkBuySystem.Cfg;
        int cols = cfg.Steps.Count + 1;
        float w = 74 + cols * 70 + 12;

        _root = new UIPanel { BackgroundColor = new Color(63, 82, 151) * 0.7f };
        _root.Width.Pixels = w;
        _root.Height.Pixels = 210;
        _root.Left.Pixels = EzBulkBuySystem.Pos.X;
        _root.Top.Pixels = EzBulkBuySystem.Pos.Y;
        _root.SetPadding(0);
        Append(_root);

        _header = new EzButton("EzBulkBuy  ≡", 0.85f);
        _header.Left.Pixels = 8;
        _header.Top.Pixels = 4;
        _header.Width.Pixels = w - 46;
        _header.Height.Pixels = 24;
        _root.Append(_header);

        _close = new EzButton("X", 0.9f);
        _close.Left.Pixels = w - 34;
        _close.Top.Pixels = 4;
        _close.Width.Pixels = 26;
        _close.Height.Pixels = 24;
        _close.OnLeftClick += (e, el) => { EzBulkBuySystem.Selected = null; };
        _root.Append(_close);

        var slot = new SlotElement();
        slot.Left.Pixels = 10;
        slot.Top.Pixels = 34;
        slot.Width.Pixels = 52;
        slot.Height.Pixels = 52;
        _root.Append(slot);

        _buy = new EzButton("КУП", 1f);
        _buy.Left.Pixels = 10;
        _buy.Top.Pixels = 94;
        _buy.Width.Pixels = 52;
        _buy.Height.Pixels = 32;
        _root.Append(_buy);

        for (int i = 0; i < cols; i++) {
            bool isMax = i >= cfg.Steps.Count;
            int step = isMax ? 0 : cfg.Steps[i];
            string label = isMax ? "max" : step.ToString();

            var plus = new EzButton("+" + label, 0.9f);
            plus.Left.Pixels = 74 + i * 70;
            plus.Top.Pixels = 34;
            plus.Width.Pixels = 64;
            plus.Height.Pixels = 30;
            plus.OnLeftClick += (e, el) => {
                if (isMax) EzBulkBuySystem.Amount = Math.Max(1, EzBulkBuySystem.MaxBuyable());
                else EzBulkBuySystem.AddStep(step);
            };
            _root.Append(plus);

            var minus = new EzButton("-" + label, 0.9f);
            minus.Left.Pixels = 74 + i * 70;
            minus.Top.Pixels = 70;
            minus.Width.Pixels = 64;
            minus.Height.Pixels = 30;
            minus.OnLeftClick += (e, el) => {
                if (isMax) EzBulkBuySystem.Amount = 1;
                else EzBulkBuySystem.SubStep(step);
            };
            _root.Append(minus);
        }

        _input = new EzButton("1", 1f);
        _input.Left.Pixels = 74;
        _input.Top.Pixels = 106;
        _input.Width.Pixels = 140;
        _input.Height.Pixels = 28;
        _input.OnLeftClick += (e, el) => { EzBulkBuySystem.Editing = true; EzBulkBuySystem.EditBuffer = ""; };
        _root.Append(_input);

        var slider = new SliderElement();
        slider.Left.Pixels = 10;
        slider.Top.Pixels = 142;
        slider.Width.Pixels = w - 20;
        slider.Height.Pixels = 22;
        _root.Append(slider);

        _alert = new UIText("", 0.75f);
        _alert.Left.Pixels = 10;
        _alert.Top.Pixels = 172;
        _root.Append(_alert);

        _statsPanel = new UIPanel { BackgroundColor = new Color(63, 82, 151) * 0.7f };
        _statsPanel.Width.Pixels = 250;
        _statsPanel.Height.Pixels = 160;
        _statsPanel.SetPadding(0);
        _stats = new StatsElement();
        _stats.Width.Pixels = 250;
        _stats.Height.Pixels = 160;
        _statsPanel.Append(_stats);
        _statsShown = false;

        _lastPos = EzBulkBuySystem.Pos;
        Recalculate();
    }

    static Color Blink() {
        return Color.Lerp(Color.Yellow, Color.Red, (float)(Math.Sin(Main.GameUpdateCount * 0.15) * 0.5 + 0.5));
    }

    public override void Update(GameTime gameTime) {
        base.Update(gameTime);
        if (EzBulkBuySystem.Selected == null || _root == null) return;
        var cfg = EzBulkBuySystem.Cfg;

        if (!_drag && _header.IsMouseHovering && Main.mouseLeft) {
            _drag = true;
            _dragOff = Main.MouseScreen - EzBulkBuySystem.Pos;
        }
        if (_drag) {
            if (Main.mouseLeft) EzBulkBuySystem.Pos = Main.MouseScreen - _dragOff;
            else { _drag = false; EzBulkBuySystem.SavePos(); }
        }

        _root.Left.Pixels = EzBulkBuySystem.Pos.X;
        _root.Top.Pixels = EzBulkBuySystem.Pos.Y;
        _statsPanel.Left.Pixels = EzBulkBuySystem.Pos.X + _root.Width.Pixels + 10;
        _statsPanel.Top.Pixels = EzBulkBuySystem.Pos.Y;
        if (_lastPos != EzBulkBuySystem.Pos) {
            _lastPos = EzBulkBuySystem.Pos;
            Recalculate();
        }

        if (cfg.ShowStats != _statsShown) {
            _statsShown = cfg.ShowStats;
            if (_statsShown) Append(_statsPanel);
            else RemoveChild(_statsPanel);
            Recalculate();
        }

        _input.SetText(EzBulkBuySystem.Editing ? EzBulkBuySystem.EditBuffer + "_" : EzBulkBuySystem.Amount.ToString());

        if (_buy.IsMouseHovering && Main.mouseLeft) {
            _hold++;
            if (_hold == 1 || (_hold > 25 && _hold % 6 == 0)) EzBulkBuySystem.DoBuy();
        }
        else _hold = 0;

        string a = "";
        if (EzBulkBuySystem.Amount > cfg.CrashWarnThreshold) a = "Слишком большое значение, возможен краш игры!";
        if (EzBulkBuySystem.AlertTimer > 0) a = EzBulkBuySystem.Alert;
        _alert.SetText(a);
        _alert.TextColor = Blink();
    }
}

// ================= ПРЕВЬЮ-СЛОТ =================
internal class SlotElement : UIElement {
    static readonly Item[] _one = new Item[1];

    protected override void DrawSelf(SpriteBatch sb) {
        var it = EzBulkBuySystem.Selected;
        if (it == null) return;
        var d = GetDimensions();
        _one[0] = it;
        float old = Main.inventoryScale;
        Main.inventoryScale = 1f;
        ItemSlot.Draw(sb, _one, 0, 0, new Vector2(d.X, d.Y), Color.White);
        Main.inventoryScale = old;
        Utils.DrawBorderString(sb, "x" + EzBulkBuySystem.Amount, new Vector2(d.X + 2, d.Y + d.Height - 14), Color.Yellow, 0.7f);
    }
}

// ================= СЛАЙДЕР =================
internal class SliderElement : UIElement {
    bool _held;

    public override void Update(GameTime gt) {
        base.Update(gt);
        var d = GetDimensions();
        float tx = d.X + 6f;
        float tw = d.Width - 12f;
        if (Main.mouseLeft && (IsMouseHovering || _held)) {
            _held = true;
            float t = Math.Clamp((Main.MouseScreen.X - tx) / tw, 0f, 1f);
            int max = Math.Max(1, EzBulkBuySystem.MaxBuyable());
            EzBulkBuySystem.Amount = Math.Clamp((int)Math.Round(Math.Exp(t * Math.Log(max))), 1, max);
        }
        if (!Main.mouseLeft) _held = false;
    }

    protected override void DrawSelf(SpriteBatch sb) {
        var d = GetDimensions();
        var px = TextureAssets.MagicPixel.Value;
        var bg = new Rectangle((int)d.X, (int)d.Y, (int)d.Width, (int)d.Height);
        sb.Draw(px, bg, new Color(25, 30, 55));

        var track = new Rectangle(bg.X + 6, bg.Y + bg.Height / 2 - 3, bg.Width - 12, 6);
        sb.Draw(px, track, new Color(70, 80, 120));

        int max = Math.Max(1, EzBulkBuySystem.MaxBuyable());
        float t = max <= 1 ? 0f : (float)(Math.Log(Math.Max(1, EzBulkBuySystem.Amount)) / Math.Log(max));
        int hx = track.X + (int)(t * (track.Width - 14));

        sb.Draw(px, new Rectangle(track.X, track.Y, hx - track.X + 7, track.Height), new Color(120, 150, 230));
        var handle = new Rectangle(hx, bg.Y + 2, 14, bg.Height - 4);
        sb.Draw(px, handle, new Color(205, 220, 255));
        sb.Draw(px, new Rectangle(handle.X + 5, handle.Y + 4, 4, handle.Height - 8), new Color(90, 105, 160));
    }
}

// ================= СТАТИСТИКА =================
internal class StatsElement : UIElement {
    protected override void DrawSelf(SpriteBatch sb) {
        var it = EzBulkBuySystem.Selected;
        if (it == null) return;
        var d = GetDimensions();
        float x = d.X + 10;
        float y = d.Y + 8;
        long price = EzBulkBuySystem.UnitPrice;
        long cost = price * EzBulkBuySystem.Amount;
        long total = EzBulkBuySystem.TotalMoney(Main.LocalPlayer);

        Utils.DrawBorderString(sb, "Что: " + it.Name, new Vector2(x, y), Color.White, 0.78f); y += 18;
        Utils.DrawBorderString(sb, "Кол-во: " + EzBulkBuySystem.Amount, new Vector2(x, y), Color.White, 0.78f); y += 18;
        Utils.DrawBorderString(sb, "Цена/шт: " + price + " мед.", new Vector2(x, y), Color.White, 0.78f); y += 18;
        double frac = total > 0 ? (double)cost / total * 100 : 0;
        Utils.DrawBorderString(sb, "Трата: " + frac.ToString("F3") + "% денег", new Vector2(x, y), Color.White, 0.78f); y += 18;
        Utils.DrawBorderString(sb, "Итого:", new Vector2(x, y), Color.White, 0.78f); y += 18;

        long plat = cost / 1000000;
        long gold = cost % 1000000 / 10000;
        long silver = cost % 10000 / 100;
        long cop = cost % 100;
        int[] ids = { ItemID.PlatinumCoin, ItemID.GoldCoin, ItemID.SilverCoin, ItemID.CopperCoin };
        long[] vals = { plat, gold, silver, cop };
        for (int i = 0; i < 4; i++) {
            var t = TextureAssets.Item[ids[i]].Value;
            sb.Draw(t, new Vector2(x + i * 58, y), null, Color.White, 0f, Vector2.Zero, 0.7f, SpriteEffects.None, 0f);
            Utils.DrawBorderString(sb, vals[i].ToString(), new Vector2(x + i * 58 + 16, y + 2), Color.White, 0.72f);
        }
    }
}