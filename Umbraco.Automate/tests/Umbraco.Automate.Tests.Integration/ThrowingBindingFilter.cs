using Umbraco.Automate.Core.Bindings;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// A binding filter that throws the first <paramref name="failures"/> times it is applied, then passes
/// the value through: an error in a connection's filter that goes away when the step is retried.
/// </summary>
internal sealed class ThrowingBindingFilter(int failures) : IBindingFilter
{
    private int _calls;

    public string Alias => "explode";

    public object? Apply(object? value, string[] args)
        => Interlocked.Increment(ref _calls) <= failures
            ? throw new InvalidOperationException("boom")
            : value;
}
