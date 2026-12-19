using Avalonia.Input;
using DrishtiRemote.App.Services;

namespace DrishtiRemote.Tests.App;

public class VirtualKeysTests
{
    [Theory]
    [InlineData(Key.A, 0x41)]
    [InlineData(Key.M, 0x4D)]
    [InlineData(Key.Z, 0x5A)]
    [InlineData(Key.D0, 0x30)]
    [InlineData(Key.D5, 0x35)]
    [InlineData(Key.D9, 0x39)]
    [InlineData(Key.NumPad0, 0x60)]
    [InlineData(Key.NumPad9, 0x69)]
    [InlineData(Key.F1, 0x70)]
    [InlineData(Key.F12, 0x7B)]
    [InlineData(Key.F24, 0x87)]
    [InlineData(Key.Back, VirtualKeys.VkBack)]
    [InlineData(Key.Tab, VirtualKeys.VkTab)]
    [InlineData(Key.Enter, VirtualKeys.VkReturn)]
    [InlineData(Key.Escape, VirtualKeys.VkEscape)]
    [InlineData(Key.Space, VirtualKeys.VkSpace)]
    [InlineData(Key.OemSemicolon, 0xBA)]
    [InlineData(Key.OemPlus, 0xBB)]
    [InlineData(Key.OemComma, 0xBC)]
    [InlineData(Key.OemMinus, 0xBD)]
    [InlineData(Key.OemPeriod, 0xBE)]
    [InlineData(Key.OemQuestion, 0xBF)]
    [InlineData(Key.OemTilde, 0xC0)]
    [InlineData(Key.OemOpenBrackets, 0xDB)]
    [InlineData(Key.OemPipe, 0xDC)]
    [InlineData(Key.OemCloseBrackets, 0xDD)]
    [InlineData(Key.OemQuotes, 0xDE)]
    [InlineData(Key.Oem8, 0xDF)]
    [InlineData(Key.Oem102, 0xE2)]
    public void TryGetVirtualKey_MapsBasicKeys(Key key, int expected)
    {
        Assert.True(VirtualKeys.TryGetVirtualKey(key, out var virtualKey, out var extended));
        Assert.Equal(expected, virtualKey);
        Assert.False(extended);
    }

    [Theory]
    [InlineData(Key.Left, 0x25)]
    [InlineData(Key.Up, 0x26)]
    [InlineData(Key.Right, 0x27)]
    [InlineData(Key.Down, 0x28)]
    [InlineData(Key.PageUp, 0x21)]
    [InlineData(Key.PageDown, 0x22)]
    [InlineData(Key.End, 0x23)]
    [InlineData(Key.Home, 0x24)]
    [InlineData(Key.Insert, 0x2D)]
    [InlineData(Key.Delete, 0x2E)]
    [InlineData(Key.PrintScreen, 0x2C)]
    [InlineData(Key.LWin, 0x5B)]
    [InlineData(Key.RWin, 0x5C)]
    [InlineData(Key.Apps, 0x5D)]
    [InlineData(Key.RightCtrl, 0xA3)]
    [InlineData(Key.RightAlt, 0xA5)]
    [InlineData(Key.NumLock, 0x90)]
    [InlineData(Key.Divide, 0x6F)]
    public void TryGetVirtualKey_MarksExtendedKeys(Key key, int expected)
    {
        Assert.True(VirtualKeys.TryGetVirtualKey(key, out var virtualKey, out var extended));
        Assert.Equal(expected, virtualKey);
        Assert.True(extended);
    }

    [Theory]
    [InlineData(Key.LeftShift, 0xA0)]
    [InlineData(Key.RightShift, 0xA1)]
    [InlineData(Key.LeftCtrl, 0xA2)]
    [InlineData(Key.LeftAlt, 0xA4)]
    public void TryGetVirtualKey_ModifiersUseNonExtendedScanCodes(Key key, int expected)
    {
        Assert.True(VirtualKeys.TryGetVirtualKey(key, out var virtualKey, out var extended));
        Assert.Equal(expected, virtualKey);
        Assert.False(extended);
    }

    [Theory]
    [InlineData(Key.A)]
    [InlineData(Key.Z)]
    [InlineData(Key.D0)]
    [InlineData(Key.D9)]
    [InlineData(Key.NumPad0)]
    [InlineData(Key.NumPad9)]
    [InlineData(Key.Space)]
    [InlineData(Key.OemSemicolon)]
    [InlineData(Key.OemQuestion)]
    [InlineData(Key.Oem102)]
    public void IsTextKey_RecognizesPrintableKeys(Key key)
    {
        Assert.True(VirtualKeys.IsTextKey(key));
    }

    [Theory]
    [InlineData(Key.F1)]
    [InlineData(Key.LeftShift)]
    [InlineData(Key.Left)]
    [InlineData(Key.Enter)]
    [InlineData(Key.Escape)]
    public void IsTextKey_RejectsNonTextKeys(Key key)
    {
        Assert.False(VirtualKeys.IsTextKey(key));
    }

    [Theory]
    [InlineData(Key.LeftCtrl, true, false, false, false)]
    [InlineData(Key.RightCtrl, true, false, false, false)]
    [InlineData(Key.LeftShift, false, false, true, false)]
    [InlineData(Key.RightShift, false, false, true, false)]
    [InlineData(Key.LeftAlt, false, true, false, false)]
    [InlineData(Key.RightAlt, false, true, false, false)]
    [InlineData(Key.LWin, false, false, false, true)]
    [InlineData(Key.RWin, false, false, false, true)]
    public void ModifierClassification_MatchesKeyRole(Key key, bool ctrl, bool alt, bool shift, bool win)
    {
        Assert.True(VirtualKeys.IsModifierKey(key));
        Assert.Equal(ctrl, VirtualKeys.IsControlKey(key));
        Assert.Equal(alt, VirtualKeys.IsAltKey(key));
        Assert.Equal(shift, VirtualKeys.IsShiftKey(key));
        Assert.Equal(win, VirtualKeys.IsWindowsKey(key));
    }

    [Theory]
    [InlineData(Key.A)]
    [InlineData(Key.F1)]
    [InlineData(Key.Enter)]
    public void NonModifiers_AreNotClassifiedAsModifiers(Key key)
    {
        Assert.False(VirtualKeys.IsModifierKey(key));
        Assert.False(VirtualKeys.IsControlKey(key));
        Assert.False(VirtualKeys.IsAltKey(key));
        Assert.False(VirtualKeys.IsShiftKey(key));
        Assert.False(VirtualKeys.IsWindowsKey(key));
    }

    [Theory]
    [InlineData(Key.None)]
    [InlineData(Key.Cancel)]
    [InlineData(Key.ImeProcessed)]
    [InlineData(Key.DeadCharProcessed)]
    public void TryGetVirtualKey_ReturnsFalseForUnmappedKeys(Key key)
    {
        Assert.False(VirtualKeys.TryGetVirtualKey(key, out var virtualKey, out var extended));
        Assert.Equal(0, virtualKey);
        Assert.False(extended);
    }
}
