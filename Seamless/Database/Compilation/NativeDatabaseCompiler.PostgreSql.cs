using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Seamless.Database.Rdbms;

namespace Seamless.Database.Compilation;

/// <summary>PostgreSQL から取り込んだ C# に出てくる、ほかの製品からの取り込みには無い式を読み解く部分。</summary>
public sealed partial class NativeDatabaseCompiler{
    private sealed partial class Binding{
        private const string postgreSqlFunctions="Seamless.Database.PostgreSql.PostgreSqlFunctions";

        // 名前に製品名の付いた演算にする。その製品の書き手だけが、元の関数へ戻せる。
        private NativeSqlOperator PostgreSqlCall(IMethodSymbol method,ExpressionSyntax[] arguments)=>new(NativeSqlOperator.PostgreSql+method.Name,
            // 整数へ直すときの上限と下限は、値ではなく、整数の型を表す。
            [..arguments.Select((argument,index)=>method.Name=="ToInteger"&&index>0?new NativeConstantExpression(this.ConstantOf(argument)):this.Expression(argument))]);

        // 日付・時刻・GUID の定数。日付と時刻は、100ナノ秒ごとの数で書いてある。
        private NativeSqlConversion? TickConstant(ExpressionSyntax expression){
            if(expression is not BaseObjectCreationExpressionSyntax{Initializer:null,ArgumentList.Arguments:{Count:1 or 2} arguments}||this.ClrType(expression) is not{} created){return null;}
            var value=this.ConstantOf(arguments[0].Expression);
            if(created.ToDisplayString()=="System.Guid"){
                return arguments.Count==1&&value is string text&&Guid.TryParseExact(text,"D",out _)?new("uniqueidentifier",new NativeConstantExpression(text)):null;
            }
            if(value is not long ticks||ticks<0||ticks>DateTime.MaxValue.Ticks){return null;}
            var digits=ticks%10==0?6:7;
            switch(created.ToDisplayString()){
                case "System.DateTime" when arguments.Count==1:return Written("datetime2","yyyy-MM-ddTHH:mm:ss.FFFFFFF");
                case "System.TimeOnly" when arguments.Count==1&&ticks<TimeSpan.TicksPerDay:return Written("time","HH:mm:ss.FFFFFFF");
                case "System.DateTimeOffset" when arguments.Count==2&&this.Symbol(arguments[1].Expression) is IFieldSymbol{IsStatic:true,Name:"Zero"}:return Written("datetimeoffset","yyyy-MM-ddTHH:mm:ss.FFFFFFF+00:00");
                default:return null;
            }
            NativeSqlConversion Written(string type,string format)=>
                new(FormattableString.Invariant($"{type}({digits})"),new NativeConstantExpression(new DateTime(ticks).ToString(format,CultureInfo.InvariantCulture)),126);
        }

        // (真か偽か NULL) switch{true=>Bit.One,false=>Bit.Zero,_=>null}。SQL では、どちらも bit。
        private NativeExpression? BitSwitch(SwitchExpressionSyntax selection){
            if(selection.Arms is not [{Pattern:ConstantPatternSyntax{Expression:var yes},WhenClause:null,Expression:var one},{Pattern:ConstantPatternSyntax{Expression:var no},WhenClause:null,Expression:var zero},
                    {Pattern:DiscardPatternSyntax,WhenClause:null,Expression:var other}]
                ||this.ConstantOf(yes) is not true||this.ConstantOf(no) is not false||!IsBitValue(one,"One")||!IsBitValue(zero,"Zero")||!this.IsNullLiteral(other)){return null;}
            var value=this.Expression(selection.GoverningExpression);
            return IsPredicate(value)?new NativeSqlOperator("Case",[value,new NativeConstantExpression(true),new NativeConstantExpression(false)]):value;

            bool IsBitValue(ExpressionSyntax expression,string name)=>this.IsBit(expression)&&this.Symbol(this.Plain(expression))?.Name==name;
        }

        // if(条件){return null;} で始まる関数。条件に合うときの答えは、いつも NULL。
        private ExpressionSyntax? NullExit(StatementSyntax statement)=>statement is IfStatementSyntax{Else:null,Statement:BlockSyntax{Statements:[ReturnStatementSyntax{Expression:{} result}]}} exit
            &&this.IsNullLiteral(result)?exit.Condition:null;

        // if(条件){return 空の行;} で始まる、表を返す関数。残りの return の式と、条件を返す。
        private (ExpressionSyntax Condition,ExpressionSyntax Rows)? EmptyExit(MethodDeclarationSyntax method){
            if(method.Body?.Statements is not [IfStatementSyntax{Else:null,Statement:BlockSyntax{Statements:[ReturnStatementSyntax{Expression:{} nothing}]}} exit,ReturnStatementSyntax{Expression:{} rows}]){return null;}
            nothing=this.Plain(nothing);
            if(nothing is InvocationExpressionSyntax{ArgumentList.Arguments:[var inner]} call&&this.Symbol(call) is IMethodSymbol{IsStatic:true,Name:"Distinct"} distinct
                &&distinct.ContainingType.ToDisplayString()=="Seamless.Linq.Set"){nothing=this.Plain(inner.Expression);}
            return this.EnumerableCall(nothing) is{Name:"Empty"}?(exit.Condition,rows):null;
        }
    }
}
