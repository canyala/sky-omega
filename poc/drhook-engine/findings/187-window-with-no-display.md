# Finding 187 — a stop at an exception did not say which exception; it does now

**Status:** seen 2027-01-02 on omega (macOS 27.0.1 arm64) in a session through drhook-mcp; changed the same day.

## What was seen

`poc/avalonia-hang-target`, a program with a window, was launched with `drhook_launch` while omega's screen was locked. The launch's reply said
`stoppedReason: exception:Unhandled`, with the stack down to `Avalonia.Native.AvaloniaNativeRenderTimer.add_Tick`, and nothing about the exception
itself. `drhook_locals` showed that frame's two arguments. What had been thrown was known only after `drhook_continue`, when the program had ended by
SIGABRT and `drhook_drain_console` gave the runtime's own last words:

    Unhandled exception. System.InvalidOperationException: Avalonia.Native was not able to start the RenderTimer. Native error code is: -6661

The program ends the same way without a debugger: with the screen locked macOS gives it no display to time its drawing by. DrHook was truthful
throughout: the stop, the end and the console were all told. It said too little at the stop.

The engine held the exception all along. `ICorDebugThread::GetCurrentException` gives it, its type was read for the exception breakpoints and sent
to the views, and a condition could ask for `ex.Message`. The reply to the one who drives the session had none of it.

## What changed

A reply at an exception's stop has `currentState.exception`: the type, the text the exception was made with, and its inner exceptions, each with
the same two.

    "exception": { "type": "System.InvalidOperationException", "message": "the order was not placed",
                   "inner": { "type": "System.ArgumentException", "message": "no such customer" } }

All of it is read from the exception's fields (`_message`, `_innerException`), so no code of the target runs. `Message` is a property: an
exception whose type computes its text holds none, and the reply then has `message: null` and says why in `messageNotStored`. Eight inner
exceptions are read below the first; a longer chain is told by `innerNotRead`. The views' stop line has the text after the type.

`ExceptionToldTest` stops at three exceptions, the third twice (thrown, then unhandled), and reads each reply. Its target counts how often the
computed text was asked for, and prints 0.

[`187-window-with-no-display.cs`](../187-window-with-no-display.cs) launches the window program as on that day. With the screen locked:

    launch stopped: exception:Unhandled
    exception at the stop: { "type": "System.InvalidOperationException",
                             "message": "Avalonia.Native was not able to start the RenderTimer. Native error code is: -6661" }
    kill: killed
    RESULT 0 not as expected

The probe and the test end the program at that stop with `drhook_kill`. Let go, a .NET program with an unhandled exception ends by `abort()`, and
macOS writes a problem report and puts up a window for it. The first runs of both did let it go: eleven such reports on omega on 2027-01-02.

## Not closed

- A nested type is named without the type around it: `Told.Computed` was told as `Computed`. The same holds for a value's type name elsewhere.
- The stack trace the exception carries is not in the reply: at the throw it is the stop's own stack, and at a later phase the stop's stack still
  has the throwing frames.
- An `AggregateException`'s other inner exceptions are not read, only the first.
