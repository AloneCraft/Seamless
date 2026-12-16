using Microsoft.AspNetCore.Components;

namespace Seamless.Management.Components;

// Esc で戻す値には DOM の textarea が区別できない NULL と CR がある。
[EventHandler("ongridrestore",typeof(ChangeEventArgs))]
public static class EventHandlers{}
