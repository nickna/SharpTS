using System.Runtime.CompilerServices;

namespace SharpTS.Compilation;

/// <summary>
/// Guards one feature's handles for one compilation. A declaration is readable immediately.
/// The feature chooses the validation order and can supply missing handles if validation fails.
/// </summary>
internal sealed class SingleAssignmentMetadata(string feature)
{
    internal bool IsComplete { get; private set; }

    internal T Require<T>(T? handle, [CallerMemberName] string name = "") where T : class =>
        handle ?? throw new InvalidOperationException($"{feature} metadata '{name}' has not been declared.");

    internal void Declare<T>(ref T? field, T value, [CallerMemberName] string name = "") where T : class
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(value);
        if (field is not null)
            throw new InvalidOperationException($"{feature} metadata '{name}' has already been declared.");
        field = value;
    }

    internal void Complete(Action validateDeclarations)
    {
        EnsureMutable();
        validateDeclarations();
        IsComplete = true;
    }

    private void EnsureMutable()
    {
        if (IsComplete)
            throw new InvalidOperationException($"{feature} metadata emission is already complete.");
    }
}
