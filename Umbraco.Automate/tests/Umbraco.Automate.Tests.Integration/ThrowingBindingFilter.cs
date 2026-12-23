using Umbraco.Automate.Core.Bindings;

namespace Umbraco.Automate.Tests.Integration;

/// <summary>
/// A binding filter that throws the first <paramref name="failures"/> times it is applied, then passes
/// the value through: an error in a connection's filter that goes away when the filter is checked again.
/// </summary>
/// <param name="failures">How many times to throw.</param>
/// <param name="error">What to throw. "boom" by default.</param>
/// <param name="onlyFirstValue">Whether to throw only for the first value it is applied to, such as one iteration's item.</param>
internal sealed class ThrowingBindingFilter(int failures, Func<Exception>? error = null, bool onlyFirstValue = false) : IBindingFilter
{
    /// <summary>A number of failures no test gets to the end of.</summary>
    public const int Always = int.MaxValue;

    private int _calls;
    private object? _firstValue;

    public string Alias => "explode";

    public object? Apply(object? value, string[] args)
        => (!onlyFirstValue || IsFirstValue(value)) && Interlocked.Increment(ref _calls) <= failures
            ? throw error?.Invoke() ?? new InvalidOperationException("boom")
            : value;

    private bool IsFirstValue(object? value)
        => Equals(Interlocked.CompareExchange(ref _firstValue, value, null) ?? value, value);
}
