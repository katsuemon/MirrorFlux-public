using System.Windows.Input;
using MirrorFlux.Models;

namespace MirrorFlux.Input;

/// <summary>Enterとビューアの自動判定で、同じ最終定義を採用する。</summary>
public static class ExtensionBindings
{
    public static ExtBindingItem? Resolve(IEnumerable<ExtBindingItem> bindings, string extension, ModifierKeys modifiers) =>
        bindings.LastOrDefault(b => b.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase) && b.Modifiers == modifiers);
}
