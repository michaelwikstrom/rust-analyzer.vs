using System;
using System.Reflection;
using EnsureThat;

namespace KS.RustAnalyzer.Infrastructure;

public sealed class ExtensionManagerAccess
{
    private readonly object _manager;
    private readonly MethodInfo _find;
    private readonly MethodInfo _disable;
    private readonly PropertyInfo _state;

    public ExtensionManagerAccess(object manager, Type contract)
    {
        _manager = EnsureArg.IsNotNull(manager, nameof(manager));
        EnsureArg.IsNotNull(contract, nameof(contract));
        _find = contract.GetMethod("TryGetInstalledExtension");
        _disable = contract.GetMethod("Disable");
        _state = _find.GetParameters()[1].ParameterType.GetElementType().GetProperty("State");
    }

    public object FindInstalled(string id)
    {
        var arguments = new object[] { id, null, };
        return (bool)_find.Invoke(_manager, arguments) ? arguments[1] : null;
    }

    public bool IsEnabled(object extension)
    {
        return extension != null && !string.Equals(
            _state.GetValue(extension)?.ToString(), "Disabled", StringComparison.OrdinalIgnoreCase);
    }

    public void Disable(object extension)
    {
        _disable.Invoke(_manager, new[] { extension, });
    }
}
