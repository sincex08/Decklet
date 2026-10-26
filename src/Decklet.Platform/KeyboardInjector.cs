using Decklet.Platform.Win32;

namespace Decklet.Platform;

/// <summary>
/// SendInput 按键注入：组合键（修饰键按下 → 主键 → 逆序释放）与 Unicode 文本。
/// </summary>
public static class KeyboardInjector
{
    public static void SendCombo(uint[] modifierVks, uint keyVk)
    {
        foreach (var m in modifierVks)
            Key(m, down: true);
        try
        {
            Key(keyVk, down: true);
            Key(keyVk, down: false);
        }
        finally
        {
            foreach (var m in modifierVks.Reverse())
                Key(m, down: false);
        }
    }

    public static void SendText(string text)
    {
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                Key(0x0D, down: true);   // VK_RETURN
                Key(0x0D, down: false);
                continue;
            }
            UnicodeKey(ch, down: true);
            UnicodeKey(ch, down: false);
        }
    }

    private static void Key(uint vk, bool down)
    {
        var input = default(NativeMethods.INPUT);
        input.type = NativeMethods.INPUT_KEYBOARD;
        input.U.ki.wVk = (ushort)vk;
        input.U.ki.dwFlags = down ? 0u : NativeMethods.KEYEVENTF_KEYUP;
        Dispatch(input);
    }

    private static void UnicodeKey(char ch, bool down)
    {
        var input = default(NativeMethods.INPUT);
        input.type = NativeMethods.INPUT_KEYBOARD;
        input.U.ki.wVk = 0;
        input.U.ki.wScan = ch;
        input.U.ki.dwFlags = (down ? 0u : NativeMethods.KEYEVENTF_KEYUP) | NativeMethods.KEYEVENTF_UNICODE;
        Dispatch(input);
    }

    private static void Dispatch(NativeMethods.INPUT input)
    {
        var buf = new[] { input };
        _ = NativeMethods.SendInput(1, buf, NativeMethods.INPUT.Size);
    }
}
