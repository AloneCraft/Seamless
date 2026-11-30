using Microsoft.SqlServer.TransactSql.ScriptDom;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer.Functions;

namespace Seamless.Database.SqlServer;

internal sealed record SqlServerSecurityPredicateBinding(SqlSecurityPredicate Predicate,RoutineCatalog Routine,IReadOnlyList<ColumnCatalog> Arguments){
    internal static SqlSecurityPredicateCall? ParseCall(string sql){
        var definition=sql.Trim();
        var expression=new TSql170Parser(true).ParseExpression(new StringReader(definition),out var errors);
        var complete=expression is not null&&expression.StartOffset==0&&expression.FragmentLength==definition.Length;
        while(expression is ParenthesisExpression parentheses){expression=parentheses.Expression;}
        if(errors.Count!=0||!complete||expression is not FunctionCall{
                CallTarget:MultiPartIdentifierCallTarget{MultiPartIdentifier.Identifiers:[var schemaName]},
                OverClause:null,WithinGroupClause:null,UniqueRowFilter:UniqueRowFilter.NotSpecified,Collation:null
            } call){
            return null;
        }
        var columns=new List<string>();
        foreach(var parameter in call.Parameters){
            if(parameter is not ColumnReferenceExpression{ColumnType:ColumnType.Regular,Collation:null,MultiPartIdentifier.Identifiers:[var column]}){return null;}
            columns.Add(column.Value);
        }
        return new(schemaName.Value,call.FunctionName.Value,columns.ToArray());
    }

    internal static bool TryBind(DatabaseCatalog catalog,SqlSecurityPredicate predicate,out SqlServerSecurityPredicateBinding? binding,out string reason){
        binding=null;
        if(predicate.Call is not {Schema.Length:>0,Function.Length:>0,Columns:not null} call){
            reason="判定式には同じ DB のスキーマ名付き関数と対象列を指定してください。";
            return false;
        }
        var collationName=catalog.DefaultCollation??SqlCollation.Default.Name;
        if(!Query.SqlValues.IsSupportedCollation(collationName)){
            reason="判定関数名と列名の照合順序に対応していません。";
            return false;
        }
        var collation=SqlCollation.Get(collationName);
        var targetSchema=Find(catalog.Schemas,schema=>Matches(schema.Name,predicate.Schema));
        var target=Find(targetSchema?.Tables,table=>Matches(table.Name,predicate.Table));
        if(target is null){
            reason="判定対象のテーブルを特定できません。";
            return false;
        }
        var functionSchema=Find(catalog.Schemas,schema=>Matches(schema.Name,call.Schema));
        var routine=Find(functionSchema?.Routines,item=>Matches(item.Name,call.Function));
        if(routine is not{Kind:RoutineKind.TableFunction,SourceObjectType:"IF",HasMutation:false}){
            reason="判定関数にはインラインテーブル値関数が必要です。";
            return false;
        }
        var parameters=routine.Parameters.OrderBy(parameter=>parameter.Ordinal).ToArray();
        if(parameters.Length!=call.Columns.Length||parameters.Any(parameter=>parameter.IsOutput||parameter.IsTableValued)){
            reason="判定関数の引数の個数または形式が一致しません。";
            return false;
        }
        var arguments=new ColumnCatalog[parameters.Length];
        for(var i=0;i<arguments.Length;i++){
            if(Find(target.Columns,column=>Matches(column.Name,call.Columns[i])) is not{} source){
                reason=$"引数 {i+1} は対象テーブルの列を直接指定してください。";
                return false;
            }
            var expected=parameters[i].Type;
            if(source.Type.Kind!=expected.Kind||!StringComparer.OrdinalIgnoreCase.Equals(source.Type.SqlTypeName,expected.SqlTypeName)){
                reason=$"引数 {i+1} の列型と判定関数の引数型が一致しません。";
                return false;
            }
            arguments[i]=source;
        }
        binding=new(predicate,routine,Array.AsReadOnly(arguments));
        reason="";
        return true;

        bool Matches(string left,string right)=>SqlCompare.Compare(left,right,collation)==0;
    }
    private static T? Find<T>(IEnumerable<T>? values,Func<T,bool> match) where T:class
        =>values?.Where(match).Take(2).ToArray() is [var value]?value:null;
}
