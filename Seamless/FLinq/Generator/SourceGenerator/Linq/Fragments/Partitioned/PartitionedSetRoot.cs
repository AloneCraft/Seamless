using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

// 独自の保存先の集合(Seamless.Collections.Partitioned の HashSet と Set)。列挙子を開かず、専用の全件読み(Iterate)で回す。
// 件数と Contains は、索引からすぐに返る。
internal sealed class PartitionedSetRoot(
    int 番号,
    string sourceExpression,
    string elementType,
    string enumeratorTypeName)
    :ProviderNativeRootBase(番号,sourceExpression,elementType,enumeratorTypeName,useEnumerableInterface: true) {
    public override string ProviderName => "PartitionedSet";
    public override string SourceVariablePrefix => "__partitionedSetIterateSource";
    public override string StrategyInterfaceTypeName => "global::Seamless.Collections.Iteration.IStrategy";
    public override string? NativeContainsExpression(string valueExpression) =>
        $"({this.SourceExpression}).Contains({valueExpression})";
}
