using SharpTS.Parsing;

namespace SharpTS.TypeSystem;

/// <summary>A bounded numeric-only consumer whose parameter cannot escape or alias another value.</summary>
public sealed record ObjectConsumerInfo(
    string ParameterName, IReadOnlyList<Expr.Set> Writes, Expr Result,
    IReadOnlySet<string> NumericFields);

/// <summary>Only a separately proven pure construction can seed the method locals directly.</summary>
internal sealed record PrivateLoopReceiverInfo(
    IReadOnlyDictionary<Expr.Get, ObjectConsumerInfo> Methods,
    IReadOnlyDictionary<string, double>? InitialValues);
