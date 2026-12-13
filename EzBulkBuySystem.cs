using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Terraria;
using Terraria.Audio;
using Terraria.GameContent;
using Terraria.GameContent.UI.Elements;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;

namespace EzBulkBuy;

public class EzBulkBuySystem : ModSystem {
    internal static Item Selected;
    internal static long Price;
    internal static int Amount = 1;
    internal static bool Editing;
    internal static string EditBuffer = "";
    internal static string Alert = "";
    internal static int AlertTimer;
    internal static Vector2 Pos = new Vector2(20f, 520f);

    public static ModKeybind SelectKey;
    internal static BulkPanel Panel;
    internal static UserInterface UI;
    internal static bool Visible;

    static bool _prevLeft;
    static int _lastShop = -1;
    static readonly HashSet<int> _stock = new HashSet<int>();

    internal static EzBulkBuyConfig Cfg => ModContent.GetInstance<EzBulkBuyConfig>();
    static string PosFile => Path.Combine(Main.SavePath, "EzBulkBuy_panel.txt");

    internal static readonly Color PanelBg = new Color(63, 82, 151) * 0.7f;
    internal static readonly Color BtnNormal = new Color(63, 82, 151) * 0.7f;
    internal static readonly Color BtnHover = new Color(95, 115, 200);
    internal static readonly Color BtnOff = new Color(55, 58, 70);
    internal static readonly Color BuyNormal = new Color(48, 115, 58) * 0.9f;
    internal static readonly Color BuyHover = new Color(70, 160, 80);
    internal static readonly Color CloseHover = new Color(155, 65, 65);
    internal static readonly Color TextDim = new Color(190, 200, 230);
    internal static readonly Color Divider = new Color(125, 145, 215) * 0.55f;

    internal static readonly int[] CoinIds = { ItemID.PlatinumCoin, ItemID.GoldCoin, ItemID.SilverCoin, ItemID.CopperCoin };
    internal static readonly Color[] CoinTint = {
        new Color(214, 236, 255), new Color(255, 206, 74),
        new Color(206, 216, 232), new Color(232, 146, 86)
    };

    internal static Color Blink() =>
        Color.Lerp(Color.Yellow, Color.Red, (float)(Math.Sin(Main.GameUpdateCount * 0.15) * 0.5 + 0.5));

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
        if (Pos.X < -600f || Pos.X > 6000f || Pos.Y < -200f || Pos.Y > 4000f)
            Pos = new Vector2(20f, 520f);

        Panel = new BulkPanel();
        Panel.Activate();
        UI = new UserInterface();
    }

    public override void PostSetupContent() {
        if (Main.dedServ) return;
        foreach (int id in CoinIds) { var _ = TextureAssets.Item[id].Value; }
    }

    public override void Unload() {
        SelectKey = null; Panel = null; UI = null; Selected = null;
        _stock.Clear();
    }

    public override void OnWorldUnload() {
        Selected = null; Amount = 1; StopTyping();;
        Alert = ""; AlertTimer = 0; Visible = false;
        _lastShop = -1; _stock.Clear();
        if (UI != null) UI.SetState(null);
    }

    public override void UpdateUI(GameTime gameTime) {
        if (Main.gameMenu || Main.LocalPlayer == null) { Visible = false; return; }

        bool open = ShopOpen;
        TrackShop(open);
        if (!open) { Selected = null; Editing = false; }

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
        if (Visible && Panel != null && Panel.BlocksInput) Main.LocalPlayer.mouseInterface = true;
    }

    public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers) {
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
            if (Visible && Selected != null) UI.Draw(Main.spriteBatch, new GameTime());
            else if (AlertTimer > 0 && !Main.gameMenu)
                Utils.DrawBorderString(Main.spriteBatch, Alert, Pos, Blink(), 0.9f);
            return true;
        }, InterfaceScaleType.UI));
    }

    static void SuppressShiftClick() {
        if (!ShopOpen) return;

        // Курсор над панелью: только помечаем интерфейс.
        // Мышь тут гасить НЕЛЬЗЯ — наш собственный UserInterface её читает
        // и без неё не увидит ни кликов, ни драга.
        if (Panel != null && Panel.BlocksInput) {
            Main.LocalPlayer.mouseInterface = true;
            return;
        }

        if (!ShiftDown) return;
        Main.mouseLeft = false;
        Main.mouseLeftRelease = false;
    }

    static void TryShiftSelect() {
        bool left = Mouse.GetState().LeftButton == ButtonState.Pressed;
        bool justPressed = left && !_prevLeft;
        _prevLeft = left;
        if (!justPressed || !ShiftDown || !ShopOpen) return;
        TryGrabHovered();
    }

    static void TrackShop(bool open) {
        if (!open) { _lastShop = -1; _stock.Clear(); return; }
        if (Main.npcShop == _lastShop) return;
        _lastShop = Main.npcShop;
        _stock.Clear();
        Item[] items = Main.instance.shop[Main.npcShop].item;
        for (int i = 0; i < items.Length; i++) {
            if (items[i] == null || items[i].IsAir) continue;
            _stock.Add(items[i].type);
        }
    }

    static void RefreshPrice() {
        if (Selected == null) { Price = 0; return; }
        Main.LocalPlayer.GetItemExpectedPrice(Selected, out var forSelling, out var forBuying);
        Price = forBuying < 0 ? 0 : forBuying;
    }

    static bool TryGrabHovered() {
        if (!ShopOpen) return false;
        Item hover = Main.HoverItem;
        if (hover == null || hover.IsAir) return false;
        if (!_stock.Contains(hover.type)) return false;

        if (hover.shopSpecialCurrency != -1) {
            SetAlert(Language.GetTextValue("Mods.EzBulkBuy.Alert.CustomCurrency"));
            return false;
        }

        Selected = hover.Clone();
        Selected.stack = 1;
        RefreshPrice();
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

        bool changed = false;
        for (int i = 0; i <= 9; i++) {
            if ((Pressed(Keys.D0 + i) || Pressed(Keys.NumPad0 + i)) && EditBuffer.Length < 9) {
                EditBuffer += i.ToString();
                changed = true;
            }
        }
        if (Pressed(Keys.Back) && EditBuffer.Length > 0) {
            EditBuffer = EditBuffer.Substring(0, EditBuffer.Length - 1);
            changed = true;
        }

        // Применяем сразу, без Enter. Буфер подгоняем под реальный кламп,
        // чтоб в поле не висело число, которое купить нельзя.
        if (changed) {
            int v = 1;
            if (EditBuffer.Length > 0 && int.TryParse(EditBuffer, out int parsed)) v = parsed;
            Amount = Math.Clamp(v, 1, Math.Max(1, MaxBuyable()));
            EditBuffer = Amount.ToString();
        }

        if (Pressed(Keys.Escape)) StopTyping();
    }

    internal static void StopTyping() {
        Editing = false;
        EditBuffer = "";
        PlayerInput.WritingText = false;
    }

    internal static long TotalMoney(Player p) {
        long s = Utils.CoinsCount(out _, p.inventory, 58, 57, 56, 55, 54);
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

    // long + ранний выход: при огромных maxStack сумма по 49 слотам
    // не влезает в int и уходит в минус — отсюда ложное "инвентарь заполнен"
    internal static long CapacityFor(Player p, int type) {
        Item probe = new Item();
        probe.SetDefaults(type);
        long max = Math.Max(1, probe.maxStack);
        long cap = 0;
        for (int i = 0; i < 50; i++) {
            Item it = p.inventory[i];
            if (it == null || it.IsAir) cap += max;
            else if (it.type == type && it.stack < max) cap += max - it.stack;
            if (cap >= int.MaxValue) return int.MaxValue;
        }
        return cap;
    }

    // Журнал возврата живёт в процессе клиента → в MP он у каждого свой
    static void RegisterSellback(int type, int count) {
        Item memo = new Item();
        memo.SetDefaults(type);
        memo.stack = count;
        Main.shopSellbackHelper.Add(memo);
    }

    static void GiveItems(Player p, int type, int amount) {
        for (int i = 0; i < 50 && amount > 0; i++) {
            Item it = p.inventory[i];
            if (it == null || it.IsAir || it.type != type) continue;
            int max = it.maxStack;
            if (it.stack >= max) continue;
            int add = (int)Math.Min(Math.Min((long)amount, (long)max - it.stack), (long)int.MaxValue - it.stack);
            it.stack += add;
            amount -= add;
            RegisterSellback(type, add);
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
            RegisterSellback(type, add);
        }
    }

    internal static void DoBuy() {
        if (Selected == null) return;
        StopTyping();
        RefreshPrice();
        var p = Main.LocalPlayer;

        int max = MaxBuyable();
        if (max < 1) { SetAlert(Language.GetTextValue("Mods.EzBulkBuy.Alert.NoMoney")); return; }
        Amount = Math.Clamp(Amount, 1, max);

        if (CapacityFor(p, Selected.type) < Amount) {
            SetAlert(Language.GetTextValue("Mods.EzBulkBuy.Alert.NoSpace"));
            return;
        }

        // снимок слотов, чтоб в MP отправить только то, что реально изменилось
        bool mp = Main.netMode == NetmodeID.MultiplayerClient;
        int[] t = new int[58], s = new int[58];
        if (mp) {
            for (int i = 0; i < 58; i++) { t[i] = p.inventory[i].type; s[i] = p.inventory[i].stack; }
        }

        if (!p.BuyItem(Price * Amount)) { SetAlert(Language.GetTextValue("Mods.EzBulkBuy.Alert.NoMoney")); return; }

        GiveItems(p, Selected.type, Amount);
        SoundEngine.PlaySound(SoundID.Item37);

        if (mp) {
            for (int i = 0; i < 58; i++) {
                if (p.inventory[i].type != t[i] || p.inventory[i].stack != s[i])
                    NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, p.whoAmI, i);
            }
        }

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

    internal static string Fit(string s, float maxW, float scale) {
        var f = FontAssets.ItemStack.Value;
        if (f.MeasureString(s).X * scale <= maxW) return s;
        while (s.Length > 1 && f.MeasureString(s + "…").X * scale > maxW)
            s = s.Substring(0, s.Length - 1);
        return s + "…";
    }

    internal static void Rounded(SpriteBatch sb, Rectangle r, Color c) {
        if (r.Width < 3 || r.Height < 3) return;
        var px = TextureAssets.MagicPixel.Value;
        sb.Draw(px, new Rectangle(r.X + 1, r.Y, r.Width - 2, r.Height), c);
        sb.Draw(px, new Rectangle(r.X, r.Y + 1, r.Width, r.Height - 2), c);
    }

    internal static void DrawCoins(SpriteBatch sb, float x, float y, long cost, float icon, float maxWidth) {
        long[] vals = { cost / 1000000, cost % 1000000 / 10000, cost % 10000 / 100, cost % 100 };
        var font = FontAssets.ItemStack.Value;
        float scale = 0.82f, gap = 5f, pad = 4f, textGap = 3f;
        float[] tw = new float[4];

        float Measure() {
            float t = 0;
            for (int i = 0; i < 4; i++) {
                tw[i] = font.MeasureString(vals[i].ToString()).X * scale;
                t += pad * 2 + icon + textGap + tw[i];
                if (i < 3) t += gap;
            }
            return t;
        }

        float total = Measure();
        if (total > maxWidth && total > 0) {
            float k = maxWidth / total;
            scale = Math.Max(0.55f, scale * k);
            icon = Math.Max(14f, icon * k);
            gap = Math.Max(3f, gap * k);
            total = Measure();
        }

        float h = icon + pad * 2, cx = x;
        for (int i = 0; i < 4; i++) {
            float gw = pad * 2 + icon + textGap + tw[i];
            var plate = new Rectangle((int)cx, (int)y, (int)gw, (int)h);
            Rounded(sb, new Rectangle(plate.X - 1, plate.Y - 1, plate.Width + 2, plate.Height + 2), CoinTint[i] * 0.32f);
            Rounded(sb, plate, new Color(18, 23, 44));
            Rounded(sb, new Rectangle(plate.X + (int)pad - 2, plate.Y + (int)pad - 2, (int)icon + 4, (int)icon + 4), CoinTint[i] * 0.17f);

            var tex = TextureAssets.Item[CoinIds[i]].Value;
            float sc = icon / Math.Max(tex.Width, tex.Height);
            sb.Draw(tex, new Vector2(cx + pad, y + pad), null, Color.White, 0f, Vector2.Zero, sc, SpriteEffects.None, 0f);

            float th = font.MeasureString(vals[i].ToString()).Y * scale;
            Utils.DrawBorderString(sb, vals[i].ToString(), new Vector2(cx + pad + icon + textGap, y + (h - th) / 2f), CoinTint[i], scale);
            cx += gw + gap;
        }
    }
}

// ================= КНОПКА =================
internal class EzButton : UIPanel {
    string _text;
    readonly float _scale;

    internal bool Enabled = true;
    internal string Hint = "";
    internal Color Normal = EzBulkBuySystem.BtnNormal;
    internal Color Hover = EzBulkBuySystem.BtnHover;
    internal event Action OnPress;

    internal EzButton(string text, float scale = 0.9f) {
        _text = text;
        _scale = scale;
        SetPadding(0);
        Width.Pixels = 62;
        Height.Pixels = 28;
        OnLeftClick += (e, el) => { if (Enabled && OnPress != null) OnPress(); };
    }

    internal void SetText(string t) { _text = t; }

    protected override void DrawSelf(SpriteBatch sb) {
        BackgroundColor = !Enabled ? EzBulkBuySystem.BtnOff : (IsMouseHovering ? Hover : Normal);
        base.DrawSelf(sb);
        var d = GetDimensions();
        var font = FontAssets.ItemStack.Value;
        Vector2 size = font.MeasureString(_text) * _scale;
        Vector2 pos = new Vector2(d.X + (d.Width - size.X) / 2f, d.Y + (d.Height - size.Y) / 2f);
        Utils.DrawBorderString(sb, _text, pos, Enabled ? Color.White : new Color(150, 155, 170), _scale);
    }
}

// ================= ТЕКСТ =================
internal class LabelElement : UIElement {
    internal string Text = "";
    internal float Scale = 0.75f;
    internal Color Tint = Color.White;
    internal bool FitToWidth = false;

    protected override void DrawSelf(SpriteBatch sb) {
        if (string.IsNullOrEmpty(Text)) return;
        var d = GetDimensions();
        string s = FitToWidth ? EzBulkBuySystem.Fit(Text, d.Width, Scale) : Text;
        Utils.DrawBorderString(sb, s, new Vector2(d.X, d.Y), Tint, Scale);
    }
}

// ================= ЦЕНА =================
internal class CostElement : UIElement {
    protected override void DrawSelf(SpriteBatch sb) {
        if (EzBulkBuySystem.Selected == null) return;
        var d = GetDimensions();
        EzBulkBuySystem.DrawCoins(sb, d.X, d.Y, EzBulkBuySystem.UnitPrice * EzBulkBuySystem.Amount, 22f, d.Width);
    }
}

// ================= ДОП. ДАННЫЕ =================
internal class StatsElement : UIElement {
    protected override void DrawSelf(SpriteBatch sb) {
        var it = EzBulkBuySystem.Selected;
        if (it == null) return;
        var d = GetDimensions();
        sb.Draw(TextureAssets.MagicPixel.Value, new Rectangle((int)d.X, (int)d.Y, (int)d.Width, 1), EzBulkBuySystem.Divider);

        float x = d.X, y = d.Y + 10;
        long price = EzBulkBuySystem.UnitPrice;
        long cost = price * EzBulkBuySystem.Amount;
        long wallet = EzBulkBuySystem.TotalMoney(Main.LocalPlayer);
        double frac = wallet > 0 ? (double)cost / wallet * 100 : 0;

        string copper = Language.GetTextValue("Mods.EzBulkBuy.Stats.Copper");
        string pcs = Language.GetTextValue("Mods.EzBulkBuy.Stats.Pcs");

        void Row(string s, Color c) {
            Utils.DrawBorderString(sb, EzBulkBuySystem.Fit(s, d.Width, 0.76f), new Vector2(x, y), c, 0.76f);
            y += 18;
        }

        Row(Language.GetTextValue("Mods.EzBulkBuy.Stats.UnitPrice") + price + copper, EzBulkBuySystem.TextDim);
        Row(Language.GetTextValue("Mods.EzBulkBuy.Stats.Total") + " " + cost + copper, Color.White);
        Row(Language.GetTextValue("Mods.EzBulkBuy.Stats.Spend") + frac.ToString("F3") + Language.GetTextValue("Mods.EzBulkBuy.Stats.OfMoney"),
            frac > 50 ? new Color(255, 190, 120) : EzBulkBuySystem.TextDim);
        Row(Language.GetTextValue("Mods.EzBulkBuy.Stats.Wallet") + wallet + copper, EzBulkBuySystem.TextDim);
        Row(Language.GetTextValue("Mods.EzBulkBuy.Stats.Available") + EzBulkBuySystem.MaxBuyable() + pcs, EzBulkBuySystem.TextDim);
    }
}

// ================= ПАНЕЛЬ =================
internal class BulkPanel : UIState {
    const int Pad = 12, BtnW = 62, Stride = 68, BaseH = 254, StatsH = 112;

    UIPanel _root;
    EzButton _header, _close, _buy, _input;
    LabelElement _name, _max, _hint, _alert;
    CostElement _cost;
    SliderElement _slider;
    StatsElement _stats;
    readonly List<EzButton> _all = new List<EzButton>();
    bool _drag, _statsShown;
    Vector2 _dragOff, _lastPos;
    int _hold, _w;

    internal bool RootHovered => _root != null && _root.IsMouseHovering;
        // курсор над панелью, либо тащим панель/ползунок — игре нельзя реагировать на мышь
    internal bool BlocksInput => _root != null &&(_root.IsMouseHovering || _drag || (_slider != null && _slider.Held));

    internal void Rebuild() {
        RemoveAllChildren();
        _all.Clear();
        var cfg = EzBulkBuySystem.Cfg;
        int cols = cfg.Steps.Count + 1;
        _w = 82 + cols * Stride;

        _root = new UIPanel { BackgroundColor = EzBulkBuySystem.PanelBg };
        _root.Width.Pixels = _w;
        _root.Height.Pixels = BaseH;
        _root.Left.Pixels = EzBulkBuySystem.Pos.X;
        _root.Top.Pixels = EzBulkBuySystem.Pos.Y;
        _root.SetPadding(0);
        Append(_root);

        _header = new EzButton("EzBulkBuy", 0.85f);
        _header.Left.Pixels = Pad;
        _header.Top.Pixels = 8;
        _header.Width.Pixels = _w - Pad * 2 - 32;
        _header.Height.Pixels = 24;
        _header.Normal = new Color(70, 90, 170) * 0.8f;
        _header.Hover = new Color(85, 105, 190);
        _root.Append(_header);

        _close = new EzButton("X", 0.9f);
        _close.Left.Pixels = _w - Pad - 26;
        _close.Top.Pixels = 8;
        _close.Width.Pixels = 26;
        _close.Height.Pixels = 24;
        _close.Hover = EzBulkBuySystem.CloseHover;
        _close.Hint = Language.GetTextValue("Mods.EzBulkBuy.UI.HintClose");
        _close.OnPress += () => { EzBulkBuySystem.Selected = null; };
        _root.Append(_close);
        _all.Add(_close);

        _name = new LabelElement { Scale = 0.8f, FitToWidth = true };
        _name.Left.Pixels = Pad;
        _name.Top.Pixels = 38;
        _name.Width.Pixels = _w - Pad * 2;
        _name.Height.Pixels = 18;
        _root.Append(_name);

        var slot = new SlotElement();
        slot.Left.Pixels = Pad;
        slot.Top.Pixels = 60;
        slot.Width.Pixels = 52;
        slot.Height.Pixels = 52;
        _root.Append(slot);

        _buy = new EzButton(Language.GetTextValue("Mods.EzBulkBuy.UI.Buy"), 1f);
        _buy.Left.Pixels = Pad;
        _buy.Top.Pixels = 118;
        _buy.Width.Pixels = 52;
        _buy.Height.Pixels = 36;
        _buy.Normal = EzBulkBuySystem.BuyNormal;
        _buy.Hover = EzBulkBuySystem.BuyHover;
        _buy.Hint = Language.GetTextValue("Mods.EzBulkBuy.UI.HintBuy");
        _root.Append(_buy);
        _all.Add(_buy);

        for (int i = 0; i < cols; i++) {
            bool isMax = i >= cfg.Steps.Count;
            int step = isMax ? 0 : cfg.Steps[i];
            string label = isMax ? "max" : step.ToString();

            var plus = new EzButton("+" + label, 0.9f);
            plus.Left.Pixels = Pad + 64 + i * Stride;
            plus.Top.Pixels = 60;
            plus.Width.Pixels = BtnW;
            plus.Height.Pixels = 28;
            plus.Hint = isMax ? Language.GetTextValue("Mods.EzBulkBuy.UI.HintPlusMax") : "";
            plus.OnPress += () => {
                if (isMax) EzBulkBuySystem.Amount = Math.Max(1, EzBulkBuySystem.MaxBuyable());
                else EzBulkBuySystem.AddStep(step);
            };
            _root.Append(plus);
            _all.Add(plus);

            var minus = new EzButton("-" + label, 0.9f);
            minus.Left.Pixels = Pad + 64 + i * Stride;
            minus.Top.Pixels = 92;
            minus.Width.Pixels = BtnW;
            minus.Height.Pixels = 28;
            minus.Hint = isMax ? Language.GetTextValue("Mods.EzBulkBuy.UI.HintMinusMax") : "";
            minus.OnPress += () => {
                if (isMax) EzBulkBuySystem.Amount = 1;
                else EzBulkBuySystem.SubStep(step);
            };
            _root.Append(minus);
            _all.Add(minus);
        }

        _input = new EzButton("1", 1f);
        _input.Left.Pixels = Pad + 64;
        _input.Top.Pixels = 124;
        _input.Width.Pixels = 130;
        _input.Height.Pixels = 28;
        _input.Hint = Language.GetTextValue("Mods.EzBulkBuy.UI.HintInput");
        _input.OnPress += () => { EzBulkBuySystem.Editing = true; EzBulkBuySystem.EditBuffer = ""; };
        _root.Append(_input);
        _all.Add(_input);

        _max = new LabelElement { Scale = 0.7f, Tint = EzBulkBuySystem.TextDim };
        _max.Left.Pixels = Pad + 202;
        _max.Top.Pixels = 130;
        _max.Width.Pixels = _w - Pad - (Pad + 202);
        _max.Height.Pixels = 18;
        _root.Append(_max);

        _slider = new SliderElement();
        _slider.Left.Pixels = Pad;
        _slider.Top.Pixels = 162;
        _slider.Width.Pixels = _w - Pad * 2;
        _slider.Height.Pixels = 20;
        _slider.Hint = Language.GetTextValue("Mods.EzBulkBuy.UI.HintSlider");
        _root.Append(_slider);

        _cost = new CostElement();
        _cost.Left.Pixels = Pad;
        _cost.Top.Pixels = 190;
        _cost.Width.Pixels = _w - Pad * 2;
        _cost.Height.Pixels = 30;
        _root.Append(_cost);

        _hint = new LabelElement { Scale = 0.72f, Tint = EzBulkBuySystem.TextDim, FitToWidth = true };
        _hint.Left.Pixels = Pad;
        _hint.Top.Pixels = 226;
        _hint.Width.Pixels = _w - Pad * 2;
        _hint.Height.Pixels = 18;
        _root.Append(_hint);

        _alert = new LabelElement { Scale = 0.75f, FitToWidth = true };
        _alert.Left.Pixels = Pad;
        _alert.Top.Pixels = 226;
        _alert.Width.Pixels = _w - Pad * 2;
        _alert.Height.Pixels = 18;
        _root.Append(_alert);

        _stats = new StatsElement();
        _stats.Left.Pixels = Pad;
        _stats.Top.Pixels = 250;
        _stats.Width.Pixels = _w - Pad * 2;
        _stats.Height.Pixels = StatsH;
        _statsShown = false;

        _lastPos = EzBulkBuySystem.Pos;
        Recalculate();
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

        float scrW = Main.screenWidth / Main.UIScale;
        float scrH = Main.screenHeight / Main.UIScale;
        EzBulkBuySystem.Pos = new Vector2(
            Math.Clamp(EzBulkBuySystem.Pos.X, -(_w - 130f), scrW - 130f),
            Math.Clamp(EzBulkBuySystem.Pos.Y, -2f, scrH - 34f));

        _root.Left.Pixels = EzBulkBuySystem.Pos.X;
        _root.Top.Pixels = EzBulkBuySystem.Pos.Y;

        if (cfg.ShowStats != _statsShown) {
            _statsShown = cfg.ShowStats;
            if (_statsShown) _root.Append(_stats);
            else _root.RemoveChild(_stats);
            _root.Height.Pixels = BaseH + (_statsShown ? StatsH : 0);
            Recalculate();
        }

        if (_lastPos != EzBulkBuySystem.Pos) {
            _lastPos = EzBulkBuySystem.Pos;
            Recalculate();
        }

        _name.Text = EzBulkBuySystem.Selected.Name;
        _max.Text = Language.GetTextValue("Mods.EzBulkBuy.UI.Max") + EzBulkBuySystem.MaxBuyable();
        _input.SetText(EzBulkBuySystem.Editing ? EzBulkBuySystem.EditBuffer + "_" : EzBulkBuySystem.Amount.ToString());
                // клик мимо поля ввода = закончили печатать
        if (EzBulkBuySystem.Editing && Main.mouseLeft && Main.mouseLeftRelease && !_input.IsMouseHovering)
            EzBulkBuySystem.StopTyping();

        bool money = EzBulkBuySystem.MaxBuyable() >= 1;
        bool space = EzBulkBuySystem.CapacityFor(Main.LocalPlayer, EzBulkBuySystem.Selected.type) >= EzBulkBuySystem.Amount;
        _buy.Enabled = money && space;

        if (_buy.IsMouseHovering && Main.mouseLeft && _buy.Enabled) {
            _hold++;
            if (_hold == 1 || (_hold > 25 && _hold % 6 == 0)) EzBulkBuySystem.DoBuy();
        }
        else _hold = 0;

        string hint = "";
        if (!money) hint = Language.GetTextValue("Mods.EzBulkBuy.Alert.NoMoney");
        else if (!space) hint = Language.GetTextValue("Mods.EzBulkBuy.Alert.NoSpace");
        else {
            foreach (var b in _all) {
                if (b.IsMouseHovering && b.Hint.Length > 0) { hint = b.Hint; break; }
            }
            if (hint.Length == 0 && _slider.IsMouseHovering) hint = _slider.Hint;
        }
        _hint.Text = hint;

        bool showAlert = EzBulkBuySystem.AlertTimer > 0;
        _alert.Text = showAlert ? EzBulkBuySystem.Alert : "";
        _alert.Tint = EzBulkBuySystem.Blink();
        if (showAlert) _hint.Text = "";

        if (!showAlert && EzBulkBuySystem.Amount > cfg.CrashWarnThreshold) {
            _alert.Text = Language.GetTextValue("Mods.EzBulkBuy.Alert.TooBig");
            _alert.Tint = EzBulkBuySystem.Blink();
            _hint.Text = "";
        }
    }
}

// ================= СЛОТ =================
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
    internal bool Held => _held;
    internal string Hint = "";

    public override void Update(GameTime gt) {
        base.Update(gt);
        var d = GetDimensions();
        float tx = d.X + 6f, tw = d.Width - 12f;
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
        EzBulkBuySystem.Rounded(sb, bg, new Color(24, 30, 56));

        var track = new Rectangle(bg.X + 7, bg.Y + bg.Height / 2 - 3, bg.Width - 14, 6);
        sb.Draw(px, track, new Color(65, 75, 115));

        int max = Math.Max(1, EzBulkBuySystem.MaxBuyable());
        float t = max <= 1 ? 0f : (float)(Math.Log(Math.Max(1, EzBulkBuySystem.Amount)) / Math.Log(max));
        int hx = track.X + (int)(t * (track.Width - 14));

        sb.Draw(px, new Rectangle(track.X, track.Y, hx - track.X + 7, track.Height), new Color(120, 150, 230));
        var handle = new Rectangle(hx, bg.Y + 2, 14, bg.Height - 4);
        EzBulkBuySystem.Rounded(sb, handle, IsMouseHovering || _held ? Color.White : new Color(205, 220, 255));
        sb.Draw(px, new Rectangle(handle.X + 5, handle.Y + 5, 4, handle.Height - 10), new Color(90, 105, 160));
    }
}