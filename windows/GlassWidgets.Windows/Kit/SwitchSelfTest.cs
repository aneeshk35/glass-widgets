using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;

namespace GlassWidgets.Windows;

/// <summary>A switch does its work once, however it's flipped: a click (the mouse and the space bar) or a screen reader.</summary>
internal sealed class SwitchSelfTest : SelfTest
{
    public override Task Run()
    {
        var done = new TaskCompletionSource();
        var t = new Thread(() =>
        {
            try { Flip(); done.SetResult(); } catch (Exception e) { done.SetException(e); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return done.Task;
    }

    private void Flip()
    {
        var calls = new List<bool>();
        var s = O.Switch(false, calls.Add, "Test");
        var peer = UIElementAutomationPeer.CreatePeerForElement(s);
        var reader = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle);
        // What a button runs when the mouse or the space bar is let go on it.
        var onClick = typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Click() => onClick.Invoke(s, null);

        Equal(peer.GetName(), "Test", "its name for a screen reader");
        Equal(peer.GetAutomationControlType(), AutomationControlType.CheckBox, "its kind for a screen reader");
        reader.Toggle();
        Equal(calls, [true], "a screen reader turns it on, once");
        Equal(reader.ToggleState, ToggleState.On, "and is told so");
        reader.Toggle();
        Equal(calls, [true, false], "a screen reader turns it off, once");
        Click();
        Equal(calls, [true, false, true], "a click turns it on, once");
        Click();
        Equal(calls, [true, false, true, false], "a click turns it off, once");

        s.IsChecked = true;
        s.IsChecked = false;
        Equal(calls.Count, 4, "showing a change made elsewhere does nothing");

        // The Widgets page shows the new state on the switch while the switch is still at work.
        var inside = 0;
        System.Windows.Controls.CheckBox? again = null;
        again = O.Switch(false, on => { inside++; again!.IsChecked = on; }, "Test");
        ((IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(again).GetPattern(PatternInterface.Toggle)).Toggle();
        Equal((inside, again.IsChecked), (1, (bool?)true), "no loop when its work sets it again");
    }
}
