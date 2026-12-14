using System.Reflection;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Seamless.Database;

/// <summary>ルーチンの入出力で C# だけからは決まらない幅、精度、保存方式。</summary>
public sealed record SqlRoutineType(SqlColumnStorage Storage){
    public int? Length{get;init;}
    public int? Precision{get;init;}
    public int? Scale{get;init;}
    public string? Schema{get;init;}
    public string? TypeName{get;init;}
    public bool IsXmlDocument{get;init;}
    public bool IsNotNull{get;init;}

    internal string ToSql(){
        var name=Storage==SqlColumnStorage.Timestamp?"rowversion":Storage.ToString().ToLowerInvariant();
        var suffix=IsNotNull?" NOT NULL":string.Empty;
        if(Storage==SqlColumnStorage.Inferred){
            return Qualified()+" READONLY";
        }
        if(Storage==SqlColumnStorage.Xml&&TypeName is not null){
            return $"xml({(IsXmlDocument?"DOCUMENT":"CONTENT")} {Qualified()})"+suffix;
        }
        if(Length is{} length){return name+"("+(length==-1?"max":Number(length))+")"+suffix;}
        if(Precision is{} precision){return name+"("+Number(precision)+","+Number(Scale??0)+")"+suffix;}
        if(Scale is{} scale){return name+"("+Number(scale)+")"+suffix;}
        return name+suffix;

        string Qualified()=>SqlServer.SqlServerSchemaScript.Quote(Schema??"dbo")+"."+
            SqlServer.SqlServerSchemaScript.Quote(TypeName??throw new FormatException("ルーチンの型名がありません。"));
        static string Number(int value)=>value.ToString(CultureInfo.InvariantCulture);
    }

    internal static SqlRoutineType Parse(string sql){
        const string notNull=" NOT NULL";
        const string readOnly=" READONLY";
        var required=sql.EndsWith(notNull,StringComparison.Ordinal);
        if(required){sql=sql[..^notNull.Length];}
        if(sql.EndsWith(readOnly,StringComparison.Ordinal)){
            var (schema,type)=Qualified(sql[..^readOnly.Length]);
            return new(SqlColumnStorage.Inferred){Schema=schema,TypeName=type};
        }
        var open=sql.IndexOf('(');
        var name=open<0?sql:sql[..open];
        if(!Enum.TryParse<SqlColumnStorage>(name,true,out var storage)||!Enum.IsDefined(storage)||storage==SqlColumnStorage.Inferred){
            throw new FormatException($"ルーチンの型 {sql} を C# の宣言で表せません。");
        }
        var rule=new SqlRoutineType(storage){IsNotNull=required};
        if(open<0){return rule;}
        if(!sql.EndsWith(')')){throw new FormatException($"ルーチンの型 {sql} の引数が閉じていません。");}
        var options=sql[(open+1)..^1];
        if(storage==SqlColumnStorage.Xml){
            const string document="DOCUMENT ";
            const string content="CONTENT ";
            var isDocument=options.StartsWith(document,StringComparison.Ordinal);
            if(!isDocument&&!options.StartsWith(content,StringComparison.Ordinal)){
                throw new FormatException($"ルーチンの XML の型 {sql} に文書・内容の指定がありません。");
            }
            var (schema,type)=Qualified(options[(isDocument?document.Length:content.Length)..]);
            return rule with{Schema=schema,TypeName=type,IsXmlDocument=isDocument};
        }
        if(storage is SqlColumnStorage.Decimal or SqlColumnStorage.Numeric){
            if(options.Split(',') is not [var precision,var scale]){throw new FormatException($"ルーチンの型 {sql} に精度と小数桁が必要です。");}
            return rule with{Precision=Number(precision),Scale=Number(scale)};
        }
        if(storage is SqlColumnStorage.Time or SqlColumnStorage.DateTime2 or SqlColumnStorage.DateTimeOffset){
            return rule with{Scale=Number(options)};
        }
        if(storage is SqlColumnStorage.Char or SqlColumnStorage.VarChar or SqlColumnStorage.NChar or SqlColumnStorage.NVarChar
            or SqlColumnStorage.Binary or SqlColumnStorage.VarBinary){
            return rule with{Length=options=="max"?-1:Number(options)};
        }
        throw new FormatException($"ルーチンの型 {sql} の引数を C# の宣言で表せません。");

        static int Number(string value)=>int.Parse(value,CultureInfo.InvariantCulture);
        static (string Schema,string Type) Qualified(string value){
            var parts=global::System.Text.RegularExpressions.Regex.Match(value,@"^\[((?:[^\]]|\]\])+)\]\.\[((?:[^\]]|\]\])+)\]$");
            if(!parts.Success){throw new FormatException($"ルーチンの型 {value} にスキーマと型名が必要です。");}
            return (parts.Groups[1].Value.Replace("]]","]",StringComparison.Ordinal),parts.Groups[2].Value.Replace("]]","]",StringComparison.Ordinal));
        }
    }
}

/// <summary>SQL Server に出力する関数または手続きの署名。処理本体は C# のメソッドに宣言する。</summary>
public sealed record SqlRoutineSignature(string Schema,string Name,SqlRoutineType[] Parameters,string[] ParameterNames){
    public SqlRoutineType? ReturnValue{get;init;}
    public SqlRoutineType[]? ReturnColumns{get;init;}
    internal string[] ParameterTypes=>this.Parameters.Select(parameter=>parameter.ToSql()).ToArray();
    internal string? ReturnSqlType=>this.ReturnValue?.ToSql();
    internal string[]? ReturnTableTypes=>this.ReturnColumns?.Select(column=>column.ToSql()).ToArray();
    public bool IsInlineTableFunction{get;init;}
    public bool IsNativeTableFunction{get;init;}
    public bool IsSchemaBound{get;init;}
    public string? NativeSnapshotLanguage{get;init;}
    public SqlServerProcedureOptions ProcedureOptions{get;init;}
    public SqlRoutineDefault[] ParameterDefaults{get;init;}=[];
}

/// <summary>SQL Server の引数順で指定する手続きの既定値。</summary>
public sealed record SqlRoutineDefault(int Ordinal,object? Value);

/// <summary>SQL Server に出力する読み取り手続きの設定。</summary>
[Flags]
public enum SqlServerProcedureOptions{None=0,NoCount=1,XactAbort=2,ReturnZero=4}

internal static class SqlRoutineSignatures{
    internal const string Field="RoutineRules";

    internal static string? ScalarSqlType(string type)=>type switch{
        "int" or "System.Int32"=>"int",
        "long" or "System.Int64"=>"bigint",
        "short" or "System.Int16"=>"smallint",
        "byte" or "System.Byte"=>"tinyint",
        "decimal" or "System.Decimal"=>"money",
        "string" or "System.String"=>"nvarchar(max)",
        "global::System.DateTime" or "System.DateTime"=>"datetime2(7)",
        "global::System.DateOnly" or "System.DateOnly"=>"date",
        _=>null
    };

    internal static SqlRoutineSignature? Find(Type database,string schema,string name)=>
        (database.GetField(Field,BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)?.GetValue(null) as SqlRoutineSignature[])
            ?.SingleOrDefault(item=>item.Schema==schema&&item.Name==name);

    internal static MethodInfo? OptionalOutputOverload(MethodInfo procedure){
        if(procedure.ReturnType!=typeof(int)||procedure.GetParameters() is not [var receiver,var output,var value]
            ||output.ParameterType!=typeof(ISqlProcedureWriteControl)||value.ParameterType!=typeof(int?).MakeByRefType()){
            return null;
        }
        var overload=procedure.DeclaringType!.GetMethod(procedure.Name,BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.DeclaredOnly,
            binder:null,[receiver.ParameterType,output.ParameterType,typeof(int?)],modifiers:null);
        if(overload is not{IsAssembly:true,IsGenericMethod:false}||overload.ReturnType!=typeof(int)
            ||overload.GetParameters()[2] is not{HasDefaultValue:true,DefaultValue:int} optional||optional.Name!=value.Name){return null;}
        return overload;
    }

    internal static IReadOnlyDictionary<(string Schema,string Name),SqlRoutineSignature> Read(INamedTypeSymbol database,Microsoft.CodeAnalysis.Compilation compilation){
        var field=database.GetMembers(Field).OfType<IFieldSymbol>().SingleOrDefault();
        if(field?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not VariableDeclaratorSyntax{
            Initializer.Value:CollectionExpressionSyntax declarations
        }){return new Dictionary<(string,string),SqlRoutineSignature>();}
        var model=compilation.GetSemanticModel(declarations.SyntaxTree);
        return declarations.Elements.OfType<ExpressionElementSyntax>().Select(item=>Parse(item.Expression,model))
            .ToDictionary(item=>(item.Schema,item.Name));
    }

    private static SqlRoutineSignature Parse(ExpressionSyntax expression,SemanticModel model){
        if(expression is not ImplicitObjectCreationExpressionSyntax { ArgumentList.Arguments:[var schema,var name,var types,var names] } signature){
            throw new FormatException("SQL Server のルーチン宣言の形が正しくありません。");
        }
        object? Value(ExpressionSyntax? value)=>value is not null&&model.GetConstantValue(value) is { HasValue:true } constant?constant.Value:null;
        ExpressionSyntax? Setting(string key)=>signature.Initializer?.Expressions.OfType<AssignmentExpressionSyntax>()
            .SingleOrDefault(item=>item.Left is IdentifierNameSyntax identifier&&identifier.Identifier.ValueText==key)?.Right;
        string[] Strings(ExpressionSyntax? value)=>Elements(value).Select(item=>(string)Value(item)!).ToArray();
        SqlRoutineType[] Types(ExpressionSyntax? value)=>Elements(value).Select(item=>ReadType(item,model)).ToArray();
        var defaultArguments=Elements(Setting(nameof(SqlRoutineSignature.ParameterDefaults))).Select(item=>
            item is ImplicitObjectCreationExpressionSyntax { ArgumentList.Arguments:[var ordinal,var value] }
                ?new SqlRoutineDefault((int)Value(ordinal.Expression)!,Value(value.Expression))
                :throw new FormatException("SQL Server の引数の既定値の宣言が正しくありません。")).ToArray();
        var result=Setting(nameof(SqlRoutineSignature.ReturnValue));
        var columns=Setting(nameof(SqlRoutineSignature.ReturnColumns));
        return new((string)Value(schema.Expression)!,(string)Value(name.Expression)!,Types(types.Expression),Strings(names.Expression)){
            ReturnValue=result is null?null:ReadType(result,model),
            ReturnColumns=columns is null?null:Types(columns),
            IsInlineTableFunction=Value(Setting(nameof(SqlRoutineSignature.IsInlineTableFunction))) is true,
            IsNativeTableFunction=Value(Setting(nameof(SqlRoutineSignature.IsNativeTableFunction))) is true,
            IsSchemaBound=Value(Setting(nameof(SqlRoutineSignature.IsSchemaBound))) is true,
            NativeSnapshotLanguage=Value(Setting(nameof(SqlRoutineSignature.NativeSnapshotLanguage))) as string,
            ProcedureOptions=(SqlServerProcedureOptions)(Value(Setting(nameof(SqlRoutineSignature.ProcedureOptions))) as int? ?? 0),
            ParameterDefaults=defaultArguments
        };
    }

    private static SqlRoutineType ReadType(ExpressionSyntax expression,SemanticModel model){
        if(model.GetOperation(expression) is not IObjectCreationOperation{
            Arguments:[{Value.ConstantValue:{HasValue:true,Value:int storage}}]} creation||!Enum.IsDefined((SqlColumnStorage)storage)){
            throw new FormatException($"ルーチンの型を型付きの C# で宣言してください。{expression}");
        }
        var values=new Dictionary<string,object?>(StringComparer.Ordinal);
        foreach(var option in creation.Initializer?.Initializers??[]){
            if(option is not ISimpleAssignmentOperation{Target:IPropertyReferenceOperation property,Value:var value}){
                throw new FormatException($"ルーチンの型の指定が正しくありません。{option.Syntax}");
            }
            var constant=value.ConstantValue;
            if(!constant.HasValue&&value is IConversionOperation{IsImplicit:true,OperatorMethod:null} conversion){
                constant=conversion.Operand.ConstantValue;
            }
            if(!constant.HasValue){
                throw new FormatException($"ルーチンの型の指定には定数式を使用してください。{option.Syntax}");
            }
            values.Add(property.Property.Name,constant.Value);
        }
        return new((SqlColumnStorage)storage){
            Length=values.GetValueOrDefault(nameof(SqlRoutineType.Length)) as int?,
            Precision=values.GetValueOrDefault(nameof(SqlRoutineType.Precision)) as int?,
            Scale=values.GetValueOrDefault(nameof(SqlRoutineType.Scale)) as int?,
            Schema=values.GetValueOrDefault(nameof(SqlRoutineType.Schema)) as string,
            TypeName=values.GetValueOrDefault(nameof(SqlRoutineType.TypeName)) as string,
            IsXmlDocument=values.GetValueOrDefault(nameof(SqlRoutineType.IsXmlDocument)) is true,
            IsNotNull=values.GetValueOrDefault(nameof(SqlRoutineType.IsNotNull)) is true
        };
    }

    private static IEnumerable<ExpressionSyntax> Elements(ExpressionSyntax? expression)=>
        expression is CollectionExpressionSyntax items?items.Elements.OfType<ExpressionElementSyntax>().Select(item=>item.Expression):[];
}
