using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Seamless.FLinq.Generator;

internal class UnionBy(int 番号,Enumerable source,Enumerable second,KeySelector keySelector):UnionBy_comparer(番号,source,second,keySelector,"null") { }

internal class UnionBy_comparer(int 番号,Enumerable source,Enumerable second,KeySelector keySelector,string comparer):SetByBase(番号,source,second,keySelector,comparer,SetOperationStrategies.ByUnion) { }
