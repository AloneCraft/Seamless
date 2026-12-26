using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Seamless.Database.SqlServer;

// 公開 C# の制約メタデータに入れる式。識別子、値、演算子を分け、任意の SQL 断片を持たせない。
public sealed record SqlServerConstraintExpression(SqlConstraintOperation Operation,SqlServerConstraintExpression? Left=null,
    SqlServerConstraintExpression? Right=null,string? Column=null,int? Integer=null,string? Literal=null,bool Unicode=false,
    string? SequenceSchema=null,string? SequenceName=null,SqlServerConstraintExpression? Alternative=null,SqlServerConstraintExpression[]? Arguments=null,
    string? FunctionSchema=null,string? FunctionName=null){
    private static readonly IReadOnlySet<string> NoColumns=new HashSet<string>(StringComparer.Ordinal);
    internal static SqlServerConstraintExpression? ParseComputed(string sql)=>Parse(sql,check:false,computed:true);
    internal static SqlServerConstraintExpression? Parse(string sql,bool check)=>Parse(sql,check,computed:false);
    private static SqlServerConstraintExpression? Parse(string sql,bool check,bool computed){
        var parser=new TSql180Parser(true);
        var input=(check?"SELECT 1 WHERE ":"SELECT ")+sql.Trim();
        using var text=new StringReader(input);
        var fragment=parser.Parse(text,out var errors);
        if(errors.Count!=0||fragment is not TSqlScript{Batches:[{Statements:[SelectStatement{Into:null,QueryExpression:QuerySpecification query}]}]}
            ||query.FromClause is not null||query.GroupByClause is not null||query.HavingClause is not null
            ||query.OrderByClause is not null||query.TopRowFilter is not null||query.SelectElements is not [SelectScalarExpression{ColumnName:null} value]){
            return null;
        }
        TSqlFragment? expression=check?query.WhereClause?.SearchCondition:value.Expression;
        if(expression is null||expression.StartOffset+expression.FragmentLength!=input.Length){return null;}
        if(check){
            var condition=predicate(query.WhereClause?.SearchCondition);
            return condition?.ReferencedFunctions().Any()==false?condition:null;
        }
        var result=scalar(value.Expression);
        return query.WhereClause is null&&(computed||result?.CanApply(NoColumns,check:false)==true)?result:null;

        static SqlServerConstraintExpression? scalar(ScalarExpression node)=>node switch{
            PrimaryExpression{Collation:not null}=>null,
            IntegerLiteral literal when int.TryParse(literal.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var number)
                =>new(SqlConstraintOperation.Int32,Integer:number),
            IntegerLiteral literal when IsNumericLiteral(literal.Value)=>new(SqlConstraintOperation.Number,Literal:literal.Value),
            NumericLiteral literal when IsNumericLiteral(literal.Value)=>new(SqlConstraintOperation.Number,Literal:literal.Value),
            StringLiteral literal=>new(SqlConstraintOperation.String,Literal:literal.Value,Unicode:literal.IsNational),
            NullLiteral=>new(SqlConstraintOperation.Null),
            UnaryExpression {UnaryExpressionType:UnaryExpressionType.Negative} unary when scalar(unary.Expression) is{} operand
                =>new(SqlConstraintOperation.Negate,Left:operand),
            ParenthesisExpression parentheses=>scalar(parentheses.Expression),
            ColumnReferenceExpression{MultiPartIdentifier.Identifiers:[var column]}=>new(SqlConstraintOperation.Column,Column:column.Value),
            FunctionCall{CallTarget:null,Parameters.Count:0} function when function.FunctionName.Value.Equals("GETDATE",StringComparison.OrdinalIgnoreCase)
                =>new(SqlConstraintOperation.GetDate),
            FunctionCall{CallTarget:null,Parameters.Count:0} function when function.FunctionName.Value.Equals("GETUTCDATE",StringComparison.OrdinalIgnoreCase)
                =>new(SqlConstraintOperation.GetUtcDate),
            FunctionCall{CallTarget:null,Parameters.Count:0} function when function.FunctionName.Value.Equals("NEWID",StringComparison.OrdinalIgnoreCase)
                =>new(SqlConstraintOperation.NewId),
            FunctionCall{CallTarget:null,Parameters.Count:0} function when function.FunctionName.Value.Equals("SYSDATETIME",StringComparison.OrdinalIgnoreCase)
                =>new(SqlConstraintOperation.SysDateTime),
            FunctionCall{CallTarget:null,Parameters.Count:0} function when function.FunctionName.Value.Equals("SYSUTCDATETIME",StringComparison.OrdinalIgnoreCase)
                =>new(SqlConstraintOperation.SysUtcDateTime),
            FunctionCall{CallTarget:null,Parameters:[var parameter]} function when function.FunctionName.Value.Equals("UPPER",StringComparison.OrdinalIgnoreCase)
                &&scalar(parameter) is{} operand=>new(SqlConstraintOperation.Upper,Left:operand),
            FunctionCall{CallTarget:null,Parameters:[var textArgument,var countArgument]} function when function.FunctionName.Value.Equals("REPLICATE",StringComparison.OrdinalIgnoreCase)
                &&scalar(textArgument) is{} source&&scalar(countArgument) is{} repetitions=>new(SqlConstraintOperation.Replicate,source,repetitions),
            NextValueForExpression{OverClause:null,Collation:null,SequenceName:{DatabaseIdentifier:null,ServerIdentifier:null,SchemaIdentifier:{} schema,BaseIdentifier:{} sequence}}
                =>new(SqlConstraintOperation.NextSequence,SequenceSchema:schema.Value,SequenceName:sequence.Value),
            FunctionCall{CallTarget:null,Parameters:[var json],OverClause:null,WithinGroupClause:null} function
                when function.FunctionName.Value.Equals("ISJSON",StringComparison.OrdinalIgnoreCase)&&scalar(json) is{} jsonInput=>new(SqlConstraintOperation.IsJson,Left:jsonInput),
            FunctionCall{CallTarget:MultiPartIdentifierCallTarget{MultiPartIdentifier.Identifiers:[var hierarchy]},Parameters.Count:0,
                OverClause:null,WithinGroupClause:null,Collation:null,UniqueRowFilter:UniqueRowFilter.NotSpecified} function
                when function.FunctionName.Value.Equals("GetLevel",StringComparison.OrdinalIgnoreCase)
                =>new(SqlConstraintOperation.HierarchyLevel,Column:hierarchy.Value),
            FunctionCall{CallTarget:MultiPartIdentifierCallTarget{MultiPartIdentifier.Identifiers:[var owner]},
                OverClause:null,WithinGroupClause:null,Collation:null,UniqueRowFilter:UniqueRowFilter.NotSpecified} userFunction
                when ReadArguments(userFunction) is{} arguments
                =>new(SqlConstraintOperation.ScalarFunction,Arguments:arguments,FunctionSchema:owner.Value,FunctionName:userFunction.FunctionName.Value),
            BinaryExpression binary when Arithmetic(binary.BinaryExpressionType) is{} operation
                &&scalar(binary.FirstExpression) is{} first&&scalar(binary.SecondExpression) is{} second
                =>new(operation,first,second),
            SearchedCaseExpression{WhenClauses:[var branch],ElseExpression:{} alternative}
                when predicate(branch.WhenExpression) is{} condition&&scalar(branch.ThenExpression) is{} matched&&scalar(alternative) is{} otherwise
                =>new(SqlConstraintOperation.Conditional,condition,matched,Alternative:otherwise),
            FunctionCall{CallTarget:null,OverClause:null,WithinGroupClause:null,Collation:null,UniqueRowFilter:UniqueRowFilter.NotSpecified} function=>SqlFunction(function),
            ConvertCall{Style:null,Collation:null,DataType:SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.Bit,Parameters.Count:0},Parameter:{} argument}
                when scalar(argument) is{} bit=>new(SqlConstraintOperation.ConvertBit,Left:bit),
            ConvertCall{Style:null,Collation:null,DataType:SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.NVarChar,Parameters:[IntegerLiteral length]},Parameter:{} argument}
                when int.TryParse(length.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var width)&&width is >=1 and <=4000
                    &&scalar(argument) is{} converted=>new(SqlConstraintOperation.ConvertNVarChar,Left:converted,Integer:width),
            TryConvertCall{Collation:null,DataType:SqlDataTypeReference{SqlDataTypeOption:SqlDataTypeOption.DateTime2,Parameters:[IntegerLiteral scale]},Parameter:{} argument,Style:{} style}
                when int.TryParse(scale.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var precision)&&precision is >=0 and <=7
                    &&scalar(argument) is{} datetime&&scalar(style) is{} format
                =>new(SqlConstraintOperation.TryConvertDateTime2,datetime,format,Integer:precision),
            _=>null
        };
        static SqlConstraintOperation? Arithmetic(BinaryExpressionType operation)=>operation switch{
            BinaryExpressionType.Add=>SqlConstraintOperation.Add,
            BinaryExpressionType.Subtract=>SqlConstraintOperation.Subtract,
            BinaryExpressionType.Multiply=>SqlConstraintOperation.Multiply,
            _=>null
        };
        static SqlServerConstraintExpression? SqlFunction(FunctionCall function){
            if(function.FunctionName.Value.Equals("DATEADD",StringComparison.OrdinalIgnoreCase)
                &&function.Parameters is [IdentifierLiteral part,var increment,var date]
                &&scalar(increment) is{} amount&&scalar(date) is{} dateValue){
                return part.Value.ToUpperInvariant() switch{
                    "DAY"=>new(SqlConstraintOperation.DateAddDay,amount,dateValue),
                    "YEAR"=>new(SqlConstraintOperation.DateAddYear,amount,dateValue),
                    _=>null
                };
            }
            if(function.FunctionName.Value.Equals("ISNULL",StringComparison.OrdinalIgnoreCase)
                &&function.Parameters is [var probe,var replacement]
                &&scalar(probe) is{} original&&scalar(replacement) is{} fallback){
                return new(SqlConstraintOperation.ReplaceNull,original,fallback);
            }
            var operation=function.FunctionName.Value.ToUpperInvariant() switch{
                "CONCAT" when function.Parameters.Count is >=2 and <=254=>SqlConstraintOperation.Concat,
                "JSON_QUERY" when function.Parameters.Count==2=>SqlConstraintOperation.JsonQuery,
                "JSON_VALUE" when function.Parameters.Count==2=>SqlConstraintOperation.JsonValue,
                _=>(SqlConstraintOperation?)null
            };
            return operation is{} known&&ReadArguments(function) is{} arguments?new(known,Arguments:arguments):null;
        }
        static SqlServerConstraintExpression[]? ReadArguments(FunctionCall function){
            var arguments=new List<SqlServerConstraintExpression>();
            foreach(var parameter in function.Parameters){
                if(scalar(parameter) is not{} argument){return null;}
                arguments.Add(argument);
            }
            return arguments.ToArray();
        }
        static SqlServerConstraintExpression? predicate(BooleanExpression? node){
            if(node is BooleanParenthesisExpression parentheses){return predicate(parentheses.Expression);}
            if(node is BooleanIsNullExpression isNull&&scalar(isNull.Expression) is{} operand){
                return new(isNull.IsNot?SqlConstraintOperation.IsNotNull:SqlConstraintOperation.IsNull,Left:operand);
            }
            if(node is LikePredicate{EscapeExpression:null} like&&scalar(like.FirstExpression) is{} input&&scalar(like.SecondExpression) is{} pattern){
                return new(like.NotDefined?SqlConstraintOperation.NotLike:SqlConstraintOperation.Like,input,pattern);
            }
            if(node is BooleanBinaryExpression binary&&predicate(binary.FirstExpression) is{} left&&predicate(binary.SecondExpression) is{} right){
                return new(binary.BinaryExpressionType==BooleanBinaryExpressionType.And?SqlConstraintOperation.And:SqlConstraintOperation.Or,left,right);
            }
            if(node is BooleanComparisonExpression comparison&&scalar(comparison.FirstExpression) is{} first&&scalar(comparison.SecondExpression) is{} second){
                var operation=comparison.ComparisonType switch{
                    BooleanComparisonType.Equals=>SqlConstraintOperation.Equal,
                    BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation=>SqlConstraintOperation.NotEqual,
                    BooleanComparisonType.LessThan=>SqlConstraintOperation.Less,
                    BooleanComparisonType.LessThanOrEqualTo=>SqlConstraintOperation.LessOrEqual,
                    BooleanComparisonType.GreaterThan=>SqlConstraintOperation.Greater,
                    BooleanComparisonType.GreaterThanOrEqualTo=>SqlConstraintOperation.GreaterOrEqual,
                    _=>(SqlConstraintOperation?)null
                };
                if(operation is not null){return new(operation.Value,first,second);}
            }
            return null;
        }
    }

    internal static bool TryJsonPropertyPath(string path,out string property){
        property="";
        if(!path.StartsWith("$.",StringComparison.Ordinal)||path.Length<3
            ||!(char.IsAsciiLetter(path[2])||path[2]=='_')){return false;}
        var name=path[2..];
        if(!name.All(character=>char.IsAsciiLetterOrDigit(character)||character=='_')){return false;}
        property=name;
        return true;
    }

    internal string ToSql()=>this.ToSql(SqlServerSchemaScript.Quote);

    internal string ToSql(Func<string,string> renderColumn)=>this switch{
        {Operation:SqlConstraintOperation.Column,Column:{Length:>0} name}=>renderColumn(name),
        {Operation:SqlConstraintOperation.Int32,Integer:{} number}=>"("+number.ToString(CultureInfo.InvariantCulture)+")",
        {Operation:SqlConstraintOperation.Number,Literal:{} number} when IsNumericLiteral(number)=>"("+number+")",
        {Operation:SqlConstraintOperation.String,Literal:{} value}=>(this.Unicode?"N'":"'")+value.Replace("'","''",StringComparison.Ordinal)+"'",
        {Operation:SqlConstraintOperation.Null}=>"NULL",
        {Operation:SqlConstraintOperation.GetDate}=>"getdate()",
        {Operation:SqlConstraintOperation.GetUtcDate}=>"getutcdate()",
        {Operation:SqlConstraintOperation.NewId}=>"newid()",
        {Operation:SqlConstraintOperation.SysDateTime}=>"sysdatetime()",
        {Operation:SqlConstraintOperation.SysUtcDateTime}=>"sysutcdatetime()",
        {Operation:SqlConstraintOperation.HierarchyLevel,Column:{Length:>0} name}=>renderColumn(name)+".GetLevel()",
        {Operation:SqlConstraintOperation.ScalarFunction,FunctionSchema:{Length:>0} schema,FunctionName:{Length:>0} function,Arguments:{} args}
            =>SqlServerSchemaScript.Quote(schema)+"."+SqlServerSchemaScript.Quote(function)
                +"("+string.Join(",",args.Select(arg=>arg.ToSql(renderColumn)))+")",
        {Operation:SqlConstraintOperation.ReplaceNull,Left:{} value,Right:{} fallback}=>"ISNULL("+value.ToSql(renderColumn)+","+fallback.ToSql(renderColumn)+")",
        {Operation:SqlConstraintOperation.DateAddDay or SqlConstraintOperation.DateAddYear,Left:{} amount,Right:{} date}
            =>"DATEADD("+(this.Operation==SqlConstraintOperation.DateAddDay?"day":"year")+","+amount.ToSql(renderColumn)+","+date.ToSql(renderColumn)+")",
        {Operation:SqlConstraintOperation.Upper,Left:{} operand}=>"upper("+operand.ToSql(renderColumn)+")",
        {Operation:SqlConstraintOperation.Replicate,Left:{} value,Right:{} count}=>"replicate("+value.ToSql(renderColumn)+","+count.ToSql(renderColumn)+")",
        {Operation:SqlConstraintOperation.NextSequence,SequenceSchema:{Length:>0} schema,SequenceName:{Length:>0} sequence}
            =>"NEXT VALUE FOR "+SqlServerSchemaScript.Quote(schema)+"."+SqlServerSchemaScript.Quote(sequence),
        {Operation:SqlConstraintOperation.IsJson,Left:{} operand}=>"ISJSON("+operand.ToSql(renderColumn)+")",
        {Operation:SqlConstraintOperation.Conditional,Left:{} condition,Right:{} matched,Alternative:{} alternative}
            =>"(CASE WHEN "+condition.ToSql(renderColumn)+" THEN "+matched.ToSql(renderColumn)+" ELSE "+alternative.ToSql(renderColumn)+" END)",
        {Operation:SqlConstraintOperation.Concat or SqlConstraintOperation.JsonQuery or SqlConstraintOperation.JsonValue,Arguments:{} args}
            =>(this.Operation switch{SqlConstraintOperation.Concat=>"CONCAT",SqlConstraintOperation.JsonQuery=>"JSON_QUERY",_=>"JSON_VALUE"})+"("+string.Join(",",args.Select(arg=>arg.ToSql(renderColumn)))+")",
        {Operation:SqlConstraintOperation.ConvertBit,Left:{} operand}=>"CONVERT(bit,"+operand.ToSql(renderColumn)+")",
        {Operation:SqlConstraintOperation.ConvertNVarChar,Left:{} operand,Integer:>=1 and <=4000}
            =>"CONVERT(nvarchar("+this.Integer.Value.ToString(CultureInfo.InvariantCulture)+"),"+operand.ToSql(renderColumn)+")",
        {Operation:SqlConstraintOperation.TryConvertDateTime2,Left:{} operand,Right:{} format,Integer:>=0 and <=7}
            =>"TRY_CONVERT(datetime2("+this.Integer.Value.ToString(CultureInfo.InvariantCulture)+"),"+operand.ToSql(renderColumn)+","+format.ToSql(renderColumn)+")",
        {Operation:SqlConstraintOperation.Negate,Left:{} operand}=>"(-"+operand.ToSql(renderColumn)+")",
        {Operation:SqlConstraintOperation.IsNull,Left:{} operand}=>"("+operand.ToSql(renderColumn)+" IS NULL)",
        {Operation:SqlConstraintOperation.IsNotNull,Left:{} operand}=>"("+operand.ToSql(renderColumn)+" IS NOT NULL)",
        {Left:{} left,Right:{} right}=>"("+left.ToSql(renderColumn)+Operator(this.Operation)+right.ToSql(renderColumn)+")",
        _=>throw new InvalidDataException("制約の式の型と引数が一致しません。")
    };

    internal bool CanApply(IReadOnlySet<string> columns,bool check){
        if(!check){return this.IsOperand(columns,allowColumns:false);}
        return this.Operation switch{
            SqlConstraintOperation.And or SqlConstraintOperation.Or=>Left?.CanApply(columns,check:true)==true&&Right?.CanApply(columns,check:true)==true,
            SqlConstraintOperation.Equal or SqlConstraintOperation.NotEqual or SqlConstraintOperation.Less or SqlConstraintOperation.LessOrEqual
                or SqlConstraintOperation.Greater or SqlConstraintOperation.GreaterOrEqual or SqlConstraintOperation.Like or SqlConstraintOperation.NotLike=>
                Left?.IsOperand(columns)==true&&Right?.IsOperand(columns)==true,
            SqlConstraintOperation.IsNull or SqlConstraintOperation.IsNotNull=>Left?.IsOperand(columns)==true&&Right is null,
            _=>false
        };
    }

    internal IEnumerable<(string Schema,string Name)> ReferencedSequences(){
        if(this.Operation==SqlConstraintOperation.NextSequence&&this.SequenceSchema is{} schema&&this.SequenceName is{} sequence){yield return (schema,sequence);}
        foreach(var dependency in this.Left?.ReferencedSequences()??[]){yield return dependency;}
        foreach(var dependency in this.Right?.ReferencedSequences()??[]){yield return dependency;}
        foreach(var dependency in this.Alternative?.ReferencedSequences()??[]){yield return dependency;}
        foreach(var dependency in (this.Arguments??[]).SelectMany(static argument=>argument.ReferencedSequences())){yield return dependency;}
    }

    internal IEnumerable<(string Schema,string Name)> ReferencedFunctions(){
        if(this.Operation==SqlConstraintOperation.ScalarFunction&&this.FunctionSchema is{} schema&&this.FunctionName is{} name){yield return (schema,name);}
        foreach(var operand in new[]{this.Left,this.Right,this.Alternative}.OfType<SqlServerConstraintExpression>().Concat(this.Arguments??[])){
            foreach(var dependency in operand.ReferencedFunctions()){yield return dependency;}
        }
    }

    internal IEnumerable<string> ReferencedColumns(){
        if(this.Column is{} column){yield return column;}
        foreach(var operand in new[]{this.Left,this.Right,this.Alternative}.OfType<SqlServerConstraintExpression>().Concat(this.Arguments??[])){
            foreach(var name in operand.ReferencedColumns()){yield return name;}
        }
    }

    internal bool CanApplyComputed(IReadOnlySet<string> columns)=>this.IsOperand(columns);

    private bool IsOperand(IReadOnlySet<string> columns,bool allowColumns=true)=>this.Operation switch{
        SqlConstraintOperation.Column or SqlConstraintOperation.HierarchyLevel=>allowColumns&&this.Column is{} name&&columns.Contains(name),
        SqlConstraintOperation.ScalarFunction=>allowColumns&&this.FunctionSchema is{Length:>0 and <=128}
            &&this.FunctionName is{Length:>0 and <=128}&&this.Arguments is{} args&&args.All(item=>item.IsOperand(columns)),
        SqlConstraintOperation.Int32=>this.Integer is not null,
        SqlConstraintOperation.Number=>this.Literal is{} number&&IsNumericLiteral(number),
        SqlConstraintOperation.String=>this.Literal is not null,
        SqlConstraintOperation.GetDate or SqlConstraintOperation.GetUtcDate or SqlConstraintOperation.NewId or SqlConstraintOperation.SysDateTime or SqlConstraintOperation.SysUtcDateTime or SqlConstraintOperation.Null=>true,
        SqlConstraintOperation.Upper=>this.Left?.IsOperand(columns,allowColumns)==true&&this.Right is null,
        SqlConstraintOperation.Replicate=>this.Left?.IsOperand(columns,allowColumns)==true&&this.Right?.IsOperand(columns,allowColumns)==true,
        SqlConstraintOperation.NextSequence=>!allowColumns&&this.Left is null&&this.Right is null&&this.SequenceSchema is{Length:>0}&&this.SequenceName is{Length:>0},
        SqlConstraintOperation.IsJson=>this.Left?.IsOperand(columns,allowColumns)==true&&this.Right is null,
        SqlConstraintOperation.Add or SqlConstraintOperation.Subtract or SqlConstraintOperation.Multiply or SqlConstraintOperation.ReplaceNull
            or SqlConstraintOperation.DateAddDay or SqlConstraintOperation.DateAddYear
            =>this.Left?.IsOperand(columns,allowColumns)==true&&this.Right?.IsOperand(columns,allowColumns)==true,
        SqlConstraintOperation.Conditional=>this.Left?.CanApply(allowColumns?columns:NoColumns,check:true)==true
            &&this.Right?.IsOperand(columns,allowColumns)==true&&this.Alternative?.IsOperand(columns,allowColumns)==true,
        SqlConstraintOperation.Concat=>this.Arguments is{Length:>=2 and <=254} concat&&concat.All(item=>item.IsOperand(columns,allowColumns)),
        SqlConstraintOperation.JsonQuery or SqlConstraintOperation.JsonValue=>this.Arguments is{Length:2} json&&json.All(item=>item.IsOperand(columns,allowColumns)),
        SqlConstraintOperation.ConvertBit=>this.Left?.IsOperand(columns,allowColumns)==true&&this.Right is null,
        SqlConstraintOperation.ConvertNVarChar=>this.Integer is >=1 and <=4000&&this.Left?.IsOperand(columns,allowColumns)==true&&this.Right is null,
        SqlConstraintOperation.TryConvertDateTime2=>this.Integer is >=0 and <=7&&this.Left?.IsOperand(columns,allowColumns)==true&&this.Right?.IsOperand(columns,allowColumns)==true,
        SqlConstraintOperation.Negate=>this.Left is {Operation:SqlConstraintOperation.Int32 or SqlConstraintOperation.Number}
            &&this.Left.IsOperand(columns,allowColumns)&&this.Right is null,
        _=>false
    };

    private static bool IsNumericLiteral(string text){
        var digits=0;
        var decimalPoint=false;
        foreach(var character in text){
            if(char.IsAsciiDigit(character)){digits++;continue;}
            if(character=='.'&&!decimalPoint){decimalPoint=true;continue;}
            return false;
        }
        return digits is >0 and <=38;
    }

    internal bool TryExactDecimal(out decimal number){
        switch(this){
            case {Operation:SqlConstraintOperation.Int32,Integer:{} integer}:
                number=integer;
                return true;
            // decimal.TryParse rounds some SQL literals beyond the CLR precision.
            case {Operation:SqlConstraintOperation.Number,Literal:{} literal}
                when literal.Length-(literal.Contains('.')?1:0)<=28:
                return decimal.TryParse(literal,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out number);
            case {Operation:SqlConstraintOperation.Negate,Left:{} operand} when operand.TryExactDecimal(out var positive):
                number=-positive;
                return true;
            default:
                number=default;
                return false;
        }
    }

    internal static string Operator(SqlConstraintOperation operation)=>operation switch{
        SqlConstraintOperation.Equal=>"=",
        SqlConstraintOperation.NotEqual=>"<>",
        SqlConstraintOperation.Less=>"<",
        SqlConstraintOperation.LessOrEqual=>"<=",
        SqlConstraintOperation.Greater=>">",
        SqlConstraintOperation.GreaterOrEqual=>">=",
        SqlConstraintOperation.And=>" AND ",
        SqlConstraintOperation.Or=>" OR ",
        SqlConstraintOperation.Like=>" LIKE ",
        SqlConstraintOperation.NotLike=>" NOT LIKE ",
        SqlConstraintOperation.Add=>"+",
        SqlConstraintOperation.Subtract=>"-",
        SqlConstraintOperation.Multiply=>"*",
        _=>throw new InvalidDataException("制約の式に未対応の演算子があります。")
    };
}

public enum SqlConstraintOperation{
    Column,Int32,GetDate,Equal,NotEqual,Less,LessOrEqual,Greater,GreaterOrEqual,And,Or,
    String,Number,Null,IsNull,IsNotNull,Like,NotLike,Negate,Upper,NewId,SysDateTime,Replicate,NextSequence,IsJson,Add,Conditional,
    Concat,JsonQuery,JsonValue,ConvertBit,TryConvertDateTime2,Subtract,Multiply,ReplaceNull,DateAddDay,DateAddYear,ConvertNVarChar,HierarchyLevel,ScalarFunction,SysUtcDateTime,GetUtcDate
}
