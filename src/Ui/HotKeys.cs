// Shortcuts that work in every program and game. A key nobody types with is given to us by Windows (RegisterHotKey), and no other
// program gets it. Any other key goes on doing its own job and we only listen (raw input): that is switched on only while such a
// shortcut exists or one is being chosen, and nothing heard is kept. No keyboard hook.
using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SoundBalancer
{
    partial class MainForm
    {
        [StructLayout(LayoutKind.Sequential)] struct RawDevice { public ushort Page, Usage; public int Flags; public IntPtr Target; }
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(RawDevice[] devices, int count, int size);
        [DllImport("user32.dll")] static extern int GetRawInputData(IntPtr h, uint command, byte[] data, ref int size, int headerSize);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] static extern short GetKeyState(int vk);
        const int WM_HOTKEY = 0x0312, WM_INPUT = 0x00FF;

        static readonly string[] HotKeyNames = { "사운드 밸런서 켜고 끄기", "말할 때 줄이기 켜고 끄기", "소리 크기 맞추기 켜고 끄기", PauseMinutes + "분 쉬기" };     // order of Settings.HotKeys
        readonly bool[] listening = new bool[4];        // not ours alone: raw input tells when it is pressed
        readonly KeyTracker tracker = new KeyTracker();
        readonly byte[] raw = new byte[48];             // RAWINPUT of a keyboard (40) or a mouse (48), 64-bit
        Action<int, bool> choosing;                     // gets every key instead while a shortcut is being chosen

        void SetHotKeys()
        {
            for (int i = 0; i < 4; i++)
            {
                int key = choosing == null ? S.HotKeys[i] : 0;
                UnregisterHotKey(Handle, i + 1);
                uint modifiers = 0x4000u | ((key & HotKey.Alt) != 0 ? 1u : 0) | ((key & HotKey.Ctrl) != 0 ? 2u : 0) | ((key & HotKey.Shift) != 0 ? 4u : 0) | ((key & HotKey.Win) != 0 ? 8u : 0);   // 0x4000: once per press
                // (refused when another program, or another of our shortcuts, has it: then we listen)
                listening[i] = key != 0 && !(HotKey.Exclusive(key) && RegisterHotKey(Handle, i + 1, modifiers, (uint)(key & 0xFFFF)));
            }
            bool all = choosing != null;
            Listen(6, all || listening.Contains(true));
            Listen(2, all || Enumerable.Range(0, 4).Any(i => listening[i] && HotKey.NeedsMouse(S.HotKeys[i])));
        }

        /// <summary>device: 6 keyboard, 2 mouse.</summary>
        void Listen(ushort device, bool on)
        {
            var d = new RawDevice { Page = 1, Usage = device, Flags = on ? 0x100 : 1, Target = on ? Handle : IntPtr.Zero };   // INPUTSINK (also without the focus) or REMOVE
            RegisterRawInputDevices(new[] { d }, 1, Marshal.SizeOf(typeof(RawDevice)));
        }

        static bool IsDown(int vk) { return GetAsyncKeyState(vk) < 0; }

        void RawInput(IntPtr handle)
        {
            int size = raw.Length;
            if (GetRawInputData(handle, 0x10000003, raw, ref size, 24) <= 0) return;
            if (BitConverter.ToInt32(raw, 0) == 1)
            {
                int flags = raw[26], vk = BitConverter.ToUInt16(raw, 30);
                if (vk > 0 && vk < 255) KeyEvent(NumberPad(vk, (flags & 2) != 0), (flags & 1) == 0);
                return;
            }
            int buttons = BitConverter.ToUInt16(raw, 28);
            if (buttons == 0) return;                   // moved
            if ((buttons & 0xC00) != 0) tracker.Spoil();
            int[] vks = { 1, 2, 4, 5, 6 };
            for (int i = 0; i < 5; i++)
            {
                if ((buttons & (1 << 2 * i)) != 0) KeyEvent(vks[i], true);
                if ((buttons & (2 << 2 * i)) != 0) KeyEvent(vks[i], false);
            }
        }

        /// <summary>With Num Lock on, the keys of the number pad are the digits, not Home or the arrows.</summary>
        static int NumberPad(int vk, bool extended)
        {
            int digit = Array.IndexOf(new[] { 0x2D, 0x23, 0x28, 0x22, 0x25, 0x0C, 0x27, 0x24, 0x26, 0x21 }, vk);
            if (extended || (digit < 0 && vk != 0x2E) || (GetKeyState(0x90) & 1) == 0) return vk;
            return digit < 0 ? 0x6E : 0x60 + digit;
        }

        void KeyEvent(int vk, bool down)
        {
            int key = tracker.Event(vk, down, Clock.Now, IsDown);
            if (choosing != null) { choosing(key, down); return; }
            for (int i = 0; i < 4 && key != 0; i++) if (listening[i] && S.HotKeys[i] == key) HotKeyPressed(i);
        }

        /// <summary>No message boxes: a game may be on the screen.</summary>
        void HotKeyPressed(int which)
        {
            if (quitting) return;
            if (which == 1 || which == 2) { ToggleFeature(which == 1); return; }
            if (which == 3 && !Paused) { Pause(); return; }
            if (E.Running) Stop();
            else if (Start(true)) noticeUntil = 0;
            else SetStatus(Missing() ?? "켜지 못했습니다. 왼쪽 아래 스위치를 눌러 보세요.");
        }

        void HotKeyDetails(VBox box)
        {
            for (int i = 0; i < 4; i++)
            {
                int which = i;
                Action<int> set = key =>
                {
                    string same = key == 0 ? null : HotKeyNames.Where((n, j) => j != which && S.HotKeys[j] == key).FirstOrDefault();
                    S.HotKeys[which] = key;
                    SaveSettings();
                    SetHotKeys();
                    if (same != null) SetStatus("'" + same + "'와 같은 키입니다. 누르면 둘 다 작동합니다.");
                    Rebuild();
                };
                var row = Line(box, HotKeyNames[i]);
                if (S.HotKeys[i] != 0) row.Right(new FlatButton("×", () => set(0), "remove", Theme.F(14), 6, 0, Theme.Bg) { AccessibleName = HotKeyNames[i] + " 단축키 지우기" }, Ui.P(6, 0, 0, 0));
                row.Right(new KeyBox(HotKeyNames[i] + " 단축키", S.HotKeys[i], Choosing, set), Ui.P(8, 0, 0, 0));
            }
            Hint(box, "칸을 누르고 쓸 키를 누르세요. 모든 키와 마우스 가운데·옆 버튼을 쓸 수 있고, 게임 중에도 됩니다. F1~F11이나 Ctrl+Alt+글자는 이 프로그램만 받습니다. " +
                      "그 밖의 키는 원래 하던 일도 그대로 하므로, 글자 하나로 정하면 채팅할 때도 작동합니다.");
        }

        void Choosing(Action<int, bool> keys)
        {
            choosing = keys;
            SetHotKeys();
            if (keys != null) tracker.Sync(IsDown);     // the key that pressed the button is still down
        }
    }

    /// <summary>Shows a shortcut. Click it, then press the new keys (click elsewhere: leave it).</summary>
    class KeyBox : FlatButton
    {
        readonly string shown;
        readonly Action<Action<int, bool>> listen;
        readonly Action<int> picked;
        bool waiting, released;
        int chosen;

        public KeyBox(string label, int key, Action<Action<int, bool>> listen, Action<int> picked) : base(HotKey.Name(key), null, "line", Theme.F(10), 12, 5)
        {
            shown = Text;
            this.listen = listen;
            this.picked = picked;
            AccessibleName = label;
            AccessibleDescription = shown;
            Command = () => { if (waiting) Finish(); else Wait(); };
        }

        void Wait()
        {
            Focus();
            waiting = true;
            released = false;
            chosen = 0;
            listen(Key);
            SetKind("line", "아무 키나 누르세요");
        }

        /// <summary>Taken when it is let go: a key still down would switch the program as soon as it is registered.</summary>
        void Key(int key, bool down)
        {
            if (released) return;
            if (HotKey.Valid(key)) SetKind("line", HotKey.Name(chosen = key));
            if (down || chosen == 0) return;
            released = true;
            Ui.After(50, Finish);        // the ordinary message of this key still has to find us waiting (Alt alone opens the window menu)
        }

        void Finish()
        {
            if (!waiting) return;
            waiting = false;
            listen(null);
            if (chosen != 0) picked(chosen);
            else SetKind("line", shown);
        }

        protected override bool ProcessCmdKey(ref Message m, Keys k) { return waiting || base.ProcessCmdKey(ref m, k); }
        protected override bool ProcessKeyMessage(ref Message m) { return waiting || base.ProcessKeyMessage(ref m); }

        /// <summary>(also when the key itself took the focus away: the Windows key, Print Screen)</summary>
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Finish(); }
    }
}
