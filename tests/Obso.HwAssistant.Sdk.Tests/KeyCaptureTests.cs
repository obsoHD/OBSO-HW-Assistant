using Obso.HwAssistant.Sdk.Lighting;

namespace Obso.HwAssistant.Sdk.Tests;

public class KeyCaptureTests
{
    const int LShift = 0xA0, LCtrl = 0xA2, RCtrl = 0xA3, RAlt = 0xA5, W = 0x57;

    static CaptureStep Down(KeyCapture c, int vk, bool repeat = false, bool ctrlShift = false) => c.KeyDown(vk, repeat, ctrlShift);

    [Fact]
    public void A_plain_key_is_recorded_on_press_and_handled()
    {
        var c = new KeyCapture();
        Assert.Equal(new CaptureStep(CaptureAction.Record, W), Down(c, W));
        Assert.Equal(CaptureAction.None, c.KeyUp(W).Action);
        Assert.Equal(CaptureAction.None, Down(c, W, repeat: true).Action);
    }

    [Fact]
    public void Ctrl_and_shift_are_recorded_on_release_only_when_used_alone()
    {
        var c = new KeyCapture();
        Assert.Equal(CaptureAction.None, Down(c, LShift).Action);
        Assert.Equal(new CaptureStep(CaptureAction.Record, LShift, Extended: false), c.KeyUp(LShift));

        Down(c, RCtrl);
        Assert.Equal(new CaptureStep(CaptureAction.Record, RCtrl, Extended: true), c.KeyUp(RCtrl));

        Down(c, LShift);
        Assert.Equal(CaptureAction.Record, Down(c, W).Action); // Shift+W: W only
        Assert.Equal(CaptureAction.None, c.KeyUp(LShift).Action);
    }

    [Fact]
    public void AltGr_records_right_alt_only()
    {
        var c = new KeyCapture();
        Down(c, LCtrl);                                   // made-up Left Ctrl
        Assert.Equal(new CaptureStep(CaptureAction.Record, RAlt), Down(c, RAlt));
        Assert.Equal(CaptureAction.None, c.KeyUp(LCtrl).Action);
    }

    [Fact]
    public void Shift_print_screen_records_print_screen_only()
    {
        var c = new KeyCapture();
        Down(c, LShift);
        Assert.Equal(new CaptureStep(CaptureAction.Record, KeyCapture.VkSnapshot, Extended: false), c.KeyUp(KeyCapture.VkSnapshot)); // no key-down from Windows
        Assert.Equal(CaptureAction.None, c.KeyUp(LShift).Action);
        Assert.Equal(0, c.PendingModifiers);

        // When Windows does send the key-down, it is recorded once
        Assert.Equal(CaptureAction.Record, Down(c, KeyCapture.VkSnapshot).Action);
        Assert.Equal(CaptureAction.None, c.KeyUp(KeyCapture.VkSnapshot).Action);
    }

    [Fact]
    public void A_click_on_the_picture_forgets_a_held_shift()
    {
        var c = new KeyCapture();
        Down(c, LShift);
        c.Reset(); // the window calls this when a key is clicked
        Assert.Equal(CaptureAction.None, c.KeyUp(LShift).Action);
    }

    [Fact]
    public void Ctrl_shift_p_toggles_pause_without_recording_the_modifiers()
    {
        var c = new KeyCapture();
        Down(c, LCtrl);
        Down(c, LShift);
        Assert.Equal(new CaptureStep(CaptureAction.TogglePause), Down(c, KeyCapture.VkP, ctrlShift: true));
        Assert.Equal(CaptureAction.None, Down(c, KeyCapture.VkP, repeat: true, ctrlShift: true).Action);
        Assert.Equal(CaptureAction.None, c.KeyUp(LShift).Action);
        Assert.Equal(CaptureAction.None, c.KeyUp(LCtrl).Action);
    }

    [Fact]
    public void While_paused_keys_are_left_to_the_window_but_esc_and_the_shortcut_still_work()
    {
        var c = new KeyCapture();
        Down(c, LShift);
        c.Paused = true;
        Assert.Equal(0, c.PendingModifiers);
        Assert.Equal(new CaptureStep(CaptureAction.None, Handled: false), Down(c, W));
        Assert.Equal(new CaptureStep(CaptureAction.None, Handled: false), Down(c, 0x09)); // Tab moves focus
        Assert.Equal(new CaptureStep(CaptureAction.None, Handled: false), c.KeyUp(LShift));
        Assert.Equal(new CaptureStep(CaptureAction.Cancel), Down(c, KeyCapture.VkEscape));
        Assert.Equal(new CaptureStep(CaptureAction.TogglePause), Down(c, KeyCapture.VkP, ctrlShift: true));
    }

    [Fact]
    public void Esc_asks_to_cancel_while_capturing_too()
    {
        var c = new KeyCapture();
        Down(c, LShift);
        Assert.Equal(new CaptureStep(CaptureAction.Cancel), Down(c, KeyCapture.VkEscape));
        Assert.Equal(CaptureAction.None, Down(c, KeyCapture.VkEscape, repeat: true).Action);
        Assert.Equal(CaptureAction.None, c.KeyUp(LShift).Action); // Shift+Esc doesn't record Shift
    }
}
