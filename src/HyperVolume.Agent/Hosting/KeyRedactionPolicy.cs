using HyperVolume.Agent.Auth;
using HyperVolume.Protocol;
using Serilog.Core;
using Serilog.Events;

namespace HyperVolume.Agent.Hosting;

/// <summary>
/// Never let Serilog's structured destructuring (<c>{@Request}</c>) emit a key: an <see cref="AuthKey"/> (on its own or
/// inside a request record) becomes <c>[redacted]</c>, a <see cref="PoolKey"/> its own redacted <c>ToString</c>.
/// Defence in depth behind the types' <c>ToString</c> overrides.
/// </summary>
public sealed class KeyRedactionPolicy : IDestructuringPolicy
{
    public const string Redacted = "[redacted]";

    public bool TryDestructure(object value, ILogEventPropertyValueFactory propertyValueFactory, out LogEventPropertyValue result)
    {
        switch (value)
        {
            case AuthKey:
                result = new ScalarValue(Redacted);
                return true;
            case PoolKey key:
                result = new ScalarValue(key.ToString());
                return true;
            default:
                result = null!;
                return false;
        }
    }
}
