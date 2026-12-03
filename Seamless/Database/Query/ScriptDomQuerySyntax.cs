using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.Query;

internal static class ScriptDomQuerySyntax{
    // Consecutive grouping parentheses consume less stack than nested calls or
    // SELECT expressions. The small-stack probes cover both boundary shapes.
    private const int ParenthesisBudget=256;
    private const int ContextualParenthesisCost=4;

    internal static TSqlFragment Parse(TSqlParser parser,string sql,out IList<ParseError> errors){
        using var input=new StringReader(sql);
        if(sql.AsSpan().Count('(')<=ParenthesisBudget/ContextualParenthesisCost){
            return parser.Parse(input,out errors);
        }
        var tokens=parser.GetTokenStream(input,out errors);
        if(errors.Count!=0){
            return new TSqlScript();
        }
        Span<byte> costs=stackalloc byte[ParenthesisBudget];
        var depth=0;
        var cost=0;
        var followsOpening=false;
        foreach(var token in tokens){
            switch(token.TokenType){
                case TSqlTokenType.WhiteSpace:
                case TSqlTokenType.SingleLineComment:
                case TSqlTokenType.MultilineComment:
                    continue;
                case TSqlTokenType.LeftParenthesis:
                    var openingCost=(byte)(depth==0||followsOpening?1:ContextualParenthesisCost);
                    cost+=openingCost;
                    if(cost>ParenthesisBudget){
                        errors.Add(new ParseError(102,token.Offset,token.Line,token.Column,
                            "SQL parenthesis nesting exceeds the query limit."));
                        return new TSqlScript();
                    }
                    costs[depth++]=openingCost;
                    followsOpening=true;
                    continue;
                case TSqlTokenType.RightParenthesis:
                    if(depth>0){cost-=costs[--depth];}
                    break;
            }
            followsOpening=false;
        }
        return parser.Parse(tokens,out errors);
    }
}
