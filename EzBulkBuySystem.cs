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
using Terraria.ModLoader;
using Terraria.UI;

namespace EzBulkBuy;

// ================= ЛОГИКА =================
public class EzBulkBuySystem : ModSystem {
    // Отладка. Поставь false, когда всё заработает.
    const bool Debug = true;

    internal static Item Selected;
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
    static int _dbgTicks;

    internal static EzBulkBuyConfig Cfg => ModContent.GetInstance<EzBulkBuyConfig>();
    static string PosFile => Path.Combine(Main.SavePath, "EzBulkBuy_panel.txt");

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
    }

    public override void OnWorldUnload() {
        Selected = null;
        Amount = 1;
        Editing = false;
        Alert = "";
        AlertTimer = 0;
        Visible = false;
        if (UI != null) UI.SetState(null);
    }

    public override void UpdateUI(GameTime gameTime) {
        _dbgTicks++;
        if (Main.gameMenu || Main.LocalPlayer == null) { Visible = false; return; }

        TryShiftSelect();
        if (SelectKey != null && SelectKey.JustPressed) TryGrabHovered();

        bool want = Selected != null && Main.npcShop >= 0;
        if (want != Visible) {
            Visible = want;
            if (want) { Panel.Rebuild(); UI.SetState(Panel); }
            else UI.SetState(null);
        }

        if (AlertTimer > 0) AlertTimer--;
        if (Visible) { HandleTyping(); UI.Update(gameTime); }
    }

    public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers) {
        int idx = layers.FindIndex(l => l.Name == "Vanilla: Mouse Text");
        if (idx < 0) return;
        layers.Insert(idx, new LegacyGameInterfaceLayer("EzBulkBuy: Panel", () => {
            if (Debug && !Main.gameMenu && Main.npcShop >= 0) DrawDebug();
            if (Visible && Selected != null) UI.Draw(Main.spriteBatch, new GameTime());
            return true;
        }, InterfaceScaleType.UI));
    }

    static void DrawDebug() {
        bool shift = Main.keyState.IsKeyDown(Keys.LeftShift) || Main.keyState.IsKeyDown(Keys.RightShift);
        string hov = Main.HoverItem == null ? "null" : (Main.HoverItem.IsAir ? "air" : Main.HoverItem.Name);
        string sel = Selected == null ? "null" : Selected.Name;
        string s = "EzBulk | shop=" + Main.npcShop + " hover=" + hov + " LMB=" + Main.mouseLeft
                 + " Shift=" + shift + " sel=" + sel + " vis=" + Visible + " tick=" + _dbgTicks;
        float y = Main.screenHeight / Main.UIScale - 70f;
        Utils.DrawBorderString(Main.spriteBatch, s, new Vector2(20f, y), Color.Yellow, 0.7f);
    }

    // Берём товар под курсором из ячеек магазина
    static bool TryGrabHovered() {
        if (Main.npcShop < 0) return false;
        Item hover = Main.HoverItem;
        if (hover == null || hover.IsAir) return false;

        Item[] shop = Main.instance.shop[Main.npcShop].item;
        for (int i = 0; i < shop.Length; i++) {
            if (shop[i] == null || shop[i].IsAir) continue;
            if (!ReferenceEquals(shop[i], hover) && shop[i].type != hover.type) continue;
            Selected = shop[i].Clone();
            Amount = 1;
            Editing = false;
            EditBuffer = "";
            return true;
        }
        return false;
    }

    // Shift + ЛКМ. Ловим НАЖАТИЕ: mouseLeftRelease ванила гасит раньше нас.
    static void TryShiftSelect() {
        if (_selCooldown > 0) { _selCooldown--; return; }
        if (Main.npcShop < 0 || !Main.mouseLeft) return;
        if (!Main.keyState.IsKeyDown(Keys.LeftShift) && !Main.keyState.IsKeyDown(Keys.RightShift)) return;
        if (!TryGrabHovered()) return;
        _selCooldown = 20;
        Main.mouseLeft = false;
        Main.mouseLeftRelease = false;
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

    internal static long UnitPrice => Selected == null ? 0 : (Selected.shopCustomPrice ?? Selected.value);

    internal static int MaxBuyable() {
        if (Selected == null) return 0;
        long price = UnitPrice;
        long byMoney = price > 0 ? TotalMoney(Main.LocalPlayer) / price : int.MaxValue;
        return (int)Math.Min(Math.Min(Selected.maxStack, byMoney), int.MaxValue);
    }

    internal static int FreeSlot(Player p) {
        for (int i = 0; i < 50; i++) {
            if (p.inventory[i] == null || p.inventory[i].IsAir) return i;
        }
        return -1;
    }

    internal static void DoBuy() {
        if (Selected == null) return;
        if (Main.netMode != NetmodeID.SinglePlayer) { SetAlert("Пока только одиночная игра"); return; }
        var p = Main.LocalPlayer;
        int max = MaxBuyable();
        if (max < 1) { SetAlert("Не хватает денег!"); return; }
        Amount = Math.Clamp(Amount, 1, max);
        int slot = FreeSlot(p);
        if (slot < 0) { SetAlert("Освободите инвентарь!"); return; }

        long cost = UnitPrice * Amount;
        if (!p.BuyItem(cost)) { SetAlert("Не хватает денег!"); return; }

        Item it = new Item();
        it.SetDefaults(Selected.type);
        it.stack = Amount;
        p.inventory[slot] = it;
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

// ================= ПАНЕЛЬ =================
internal class BulkPanel : UIState {
    UIPanel _root, _statsPanel;
    UITextPanel<string> _header, _close, _buy, _input;
    UIText _alert;
    SliderElement _slider;
    StatsElement _stats;
    bool _drag, _statsShown;
    Vector2 _dragOff, _lastPos;
    int _hold;

    internal void Rebuild() {
        RemoveAllChildren();
        var cfg = EzBulkBuySystem.Cfg;
        int cols = cfg.Steps.Count + 1;
        float w = 74 + cols * 56 + 10;

        _root = new UIPanel { BackgroundColor = new Color(30, 36, 66) };
        _root.Width.Pixels = w;
        _root.Height.Pixels = 186;
        _root.Left.Pixels = EzBulkBuySystem.Pos.X;
        _root.Top.Pixels = EzBulkBuySystem.Pos.Y;
        _root.SetPadding(0);
        Append(_root);

        _header = Btn("EzBulkBuy  ≡", 0.75f);
        _header.Left.Pixels = 8;
        _header.Top.Pixels = 4;
        _header.Width.Pixels = w - 46;
        _header.Height.Pixels = 22;
        _root.Append(_header);

        _close = Btn("X", 0.8f);
        _close.Left.Pixels = w - 34;
        _close.Top.Pixels = 4;
        _close.Width.Pixels = 26;
        _close.Height.Pixels = 22;
        _close.OnLeftClick += (e, el) => { EzBulkBuySystem.Selected = null; };
        _root.Append(_close);

        var slot = new SlotElement();
        slot.Left.Pixels = 10;
        slot.Top.Pixels = 32;
        slot.Width.Pixels = 52;
        slot.Height.Pixels = 52;
        _root.Append(slot);

        _buy = Btn("КУП", 0.85f);
        _buy.Left.Pixels = 10;
        _buy.Top.Pixels = 90;
        _buy.Width.Pixels = 52;
        _buy.Height.Pixels = 28;
        _root.Append(_buy);

        for (int i = 0; i < cols; i++) {
            bool isMax = i >= cfg.Steps.Count;
            int step = isMax ? 0 : cfg.Steps[i];
            string label = isMax ? "max" : step.ToString();

            var plus = Btn("+" + label, 0.8f);
            plus.Left.Pixels = 74 + i * 56;
            plus.Top.Pixels = 32;
            plus.Width.Pixels = 52;
            plus.Height.Pixels = 26;
            plus.OnLeftClick += (e, el) => {
                if (isMax) EzBulkBuySystem.Amount = Math.Max(1, EzBulkBuySystem.MaxBuyable());
                else EzBulkBuySystem.AddStep(step);
            };
            _root.Append(plus);

            var minus = Btn("-" + label, 0.8f);
            minus.Left.Pixels = 74 + i * 56;
            minus.Top.Pixels = 62;
            minus.Width.Pixels = 52;
            minus.Height.Pixels = 26;
            minus.OnLeftClick += (e, el) => {
                if (isMax) EzBulkBuySystem.Amount = 1;
                else EzBulkBuySystem.SubStep(step);
            };
            _root.Append(minus);
        }

        _input = Btn("1", 0.9f);
        _input.Left.Pixels = 74;
        _input.Top.Pixels = 92;
        _input.Width.Pixels = 120;
        _input.Height.Pixels = 26;
        _input.OnLeftClick += (e, el) => { EzBulkBuySystem.Editing = true; EzBulkBuySystem.EditBuffer = ""; };
        _root.Append(_input);

        _slider = new SliderElement();
        _slider.Left.Pixels = 10;
        _slider.Top.Pixels = 126;
        _slider.Width.Pixels = w - 20;
        _slider.Height.Pixels = 16;
        _root.Append(_slider);

        _alert = new UIText("", 0.78f);
        _alert.Left.Pixels = 10;
        _alert.Top.Pixels = 150;
        _root.Append(_alert);

        _statsPanel = new UIPanel { BackgroundColor = new Color(30, 36, 66) };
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

    static UITextPanel<string> Btn(string text, float scale) {
        var b = new UITextPanel<string>(text, scale, false) { BackgroundColor = new Color(40, 50, 92) };
        b.OnMouseOver += (e, el) => ((UIPanel)el).BackgroundColor = new Color(70, 90, 160);
        b.OnMouseOut += (e, el) => ((UIPanel)el).BackgroundColor = new Color(40, 50, 92);
        return b;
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
    protected override void DrawSelf(SpriteBatch sb) {
        var d = GetDimensions();
        var pos = new Vector2(d.X, d.Y);
        var back = TextureAssets.InventoryBack.Value;
        sb.Draw(back, pos, null, Color.White, 0f, Vector2.Zero, d.Width / back.Width, SpriteEffects.None, 0f);

        var it = EzBulkBuySystem.Selected;
        if (it == null) return;
        var tex = TextureAssets.Item[it.type].Value;
        float sc = Math.Min(30f / tex.Width, 30f / tex.Height);
        sb.Draw(tex, pos + new Vector2(d.Width / 2, d.Height / 2), null, Color.White, 0f, tex.Size() / 2f, sc, SpriteEffects.None, 0f);
        Utils.DrawBorderString(sb, "x" + EzBulkBuySystem.Amount, pos + new Vector2(2, d.Height - 16), Color.Yellow, 0.7f);
    }
}

// ================= ЛОГ-ПОЛЗУНОК =================
internal class SliderElement : UIElement {
    bool _held;

    public override void Update(GameTime gt) {
        base.Update(gt);
        var d = GetDimensions();
        if (Main.mouseLeft && (IsMouseHovering || _held)) {
            _held = true;
            float t = Math.Clamp((Main.MouseScreen.X - d.X) / d.Width, 0f, 1f);
            int max = Math.Max(1, EzBulkBuySystem.MaxBuyable());
            EzBulkBuySystem.Amount = Math.Clamp((int)Math.Round(Math.Exp(t * Math.Log(max))), 1, max);
        }
        if (!Main.mouseLeft) _held = false;
    }

    protected override void DrawSelf(SpriteBatch sb) {
        var d = GetDimensions();
        sb.Draw(TextureAssets.MagicPixel.Value, new Rectangle((int)d.X, (int)d.Y + 6, (int)d.Width, 4), new Color(60, 65, 90));
        int max = Math.Max(1, EzBulkBuySystem.MaxBuyable());
        float t = max <= 1 ? 0f : (float)(Math.Log(Math.Max(1, EzBulkBuySystem.Amount)) / Math.Log(max));
        sb.Draw(TextureAssets.MagicPixel.Value, new Rectangle((int)(d.X + t * (d.Width - 12)), (int)d.Y, 12, 16), new Color(120, 140, 220));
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