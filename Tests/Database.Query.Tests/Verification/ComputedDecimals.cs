using System.Runtime.Loader;
using Seamless.Database;
using Seamless.Database.Compilation;
using Seamless.Database.MySql;
using Seamless.Database.Oracle;
using Seamless.Database.Rdbms;
using Seamless.Database.SqlServer;
using Seamless.Database.Transfer;
using Test.SourceGenerator;
using Xunit.Abstractions;

namespace Database.Verification.Tests;

/// <summary>小数の計算列の桁。C# の decimal は桁を持たないので、丸めと、式から決まらない桁を、C# に書く。</summary>
public sealed class ComputedDecimals(ITestOutputHelper output){
    private static readonly DatabaseType integer=new(DatabaseTypeKind.Int32,false,SqlTypeName:"int");
    private static DatabaseType Decimal(int precision,int scale)=>new(DatabaseTypeKind.Decimal,false,Precision:(byte)precision,Scale:(byte)scale,SqlTypeName:"decimal");
    private static readonly DatabaseType money=new(DatabaseTypeKind.Decimal,false,8,Precision:19,Scale:4,SqlTypeName:"money");
    private static readonly Dictionary<string,object> values=new(StringComparer.Ordinal){["Id"]=1,["A"]=1.2345678901m,["B"]=1.2345678901m,["M"]=1.2345m,["N"]=1.2345m};

    private static DatabaseCatalog Catalog(string formula,DatabaseType type)=>new("Amounts",[new("dbo",[new("Line",[
        new(0,"Id",integer,false),new(1,"A",Decimal(30,10),false),new(2,"B",Decimal(30,10),false),new(3,"M",money,false),new(4,"N",money,false),
        new(5,"Many",new(DatabaseTypeKind.Int16,false,SqlTypeName:"smallint"),false),new(6,"Total",type,false,ComputedDefinition:formula)
    ],new("PK_Line",[new("Id",false)]))])],"Latin1_General_100_CI_AS");

    private static IEnumerable<GeneratedDatabase> Import(DatabaseCatalog catalog){
        var options=new ViewImportOptions(new SqlServerViewTranslator());
        yield return CSharpDatabaseGenerator.GenerateManagedImport(catalog,options);
        yield return CSharpDatabaseGenerator.Generate(catalog,options);
    }

    private static void Open(GeneratedDatabase generated,Action<SeamlessCatalog,object?> verify,short many=7){
        var context=new AssemblyLoadContext(nameof(ComputedDecimals),isCollectible:true);
        try{
            var assembly=TranslatedViewImport.Compile(context,generated);
            var row=assembly.GetType(generated.TypeNamespace+".Tables.dbo.Line",true)!;
            var item=GeneratedRecordShape.TryCreate(row)!.Create(name=>{
                var target=row.GetProperty(name)!.PropertyType;
                var value=name=="Many"?many:values[name];
                return target.IsInstanceOfType(value)?value:Activator.CreateInstance(target,value)!;
            });
            verify(SeamlessCatalogReader.Read(assembly.GetType(generated.TypeFullName,true)!),row.GetProperty("Total")!.GetValue(item));
        }finally{context.Unload();}
    }
    private static ColumnCatalog Total(SeamlessCatalog restored)=>restored.Catalog.Schemas.Single().Tables.Single().Columns.Single(static column=>column.Name=="Total");

    /// <summary>SQL Server が小数の桁を削る計算で、取り込んだ C# も同じ値を返し、書き出すと元の式に戻ること。期待する型と値は、SQL Server 2025 で同じ計算列を作って読んだ物。</summary>
    [Theory]
    [InlineData("([A]*[B])","decimal",38,6,"1.524158")]
    [InlineData("([M]*[N])","money",19,4,"1.5240")]
    [InlineData("(isnull(([M]*((1.0)-[N]))*[Many],(0.0)))","decimal",38,6,"-2.026430")]
    [InlineData("([M]*[Many])","money",19,4,"8.6415")]
    [InlineData("([A]+(1))","decimal",31,10,"2.2345678901")]
    public void ImportedFormulasRoundLikeSqlServer(string formula,string name,int precision,int scale,string expected){
        var type=name=="money"?money:Decimal(precision,scale);
        foreach(var generated in Import(Catalog(formula,type))){
            Assert.DoesNotContain(generated.Compatibility,static issue=>issue.Code=="COMPUTED_GETTER_NOT_TRANSLATED");
            Open(generated,(restored,value)=>{
                Assert.Equal(decimal.Parse(expected,System.Globalization.CultureInfo.InvariantCulture),Assert.IsType<decimal>(value));
                Assert.Empty(restored.Issues);
                var total=Total(restored);
                Assert.Equal((name,precision,scale),(total.Type.SqlTypeName,(int)total.Type.Precision!,(int)total.Type.Scale!));
                Assert.Equal(SqlServerConstraintExpression.ParseComputed(formula)!.ToSql(),total.ComputedDefinition);
            });
        }
    }

    /// <summary>計算列に、式から決まる桁と違う桁を宣言できる製品がある。その桁だけを C# に書き、読み戻すと元の桁になること。</summary>
    [Theory]
    [InlineData("([M]*[Many])",20,6,true)]
    [InlineData("([Many]*[Many])",10,0,true)]
    [InlineData("([A]+(1))",35,12,true)]
    [InlineData("([A]+(1))",31,10,false)]
    public void DeclaredDigitsAreKeptWhenTheyDifferFromTheFormula(string formula,int precision,int scale,bool written){
        foreach(var generated in Import(Catalog(formula,Decimal(precision,scale)))){
            var text=string.Concat(generated.Files.SelectMany(static file=>file.Content).Where(static letter=>!char.IsWhiteSpace(letter)));
            Assert.Equal(written,text.Contains($"new(nameof(Total)){{Precision={precision},Scale={scale}}}",StringComparison.Ordinal));
            Open(generated,(restored,_)=>{
                Assert.Empty(restored.Issues);
                Assert.Equal((precision,scale),((int)Total(restored).Type.Precision!,(int)Total(restored).Type.Scale!));
            });
        }
    }

    /// <summary>小数の桁を削らない製品から来た計算列は、C# でも丸めず、元の値を返すこと。</summary>
    [Fact]
    public void FormulasOfOtherProductsAreNotRounded(){
        foreach(var generated in Import(Catalog("([A]*[B])",Decimal(38,20)))){
            Open(generated,(restored,value)=>{
                Assert.Equal(1.2345678901m*1.2345678901m,value);
                Assert.Equal((38,20),((int)Total(restored).Type.Precision!,(int)Total(restored).Type.Scale!));
                Assert.Contains("小数は 20 桁",Assert.Single(restored.Issues).Difference,StringComparison.Ordinal);
            });
        }
    }

    /// <summary>SQL なら丸められる計算を、丸めずに書いた C# は、どの製品へも書き出さず、理由を出すこと。同じ桁に丸めて書けば、書き出せること。</summary>
    [Fact]
    public void UnroundedFormulasAreRefusedWithTheReason(){
        const string rounded="global::Seamless.Database.SqlServer.Functions.SqlArithmetic.Fit(this.A*this.B,38,6)!.Value";
        foreach(var generated in Import(Catalog("([A]*[B])",Decimal(38,6)))){
            GeneratedDatabase With(string code)=>generated with{Files=[..generated.Files.Select(file=>file with{Content=file.Content.Replace(rounded,code,StringComparison.Ordinal)})]};
            Assert.Contains(generated.Files,static file=>file.Content.Contains(rounded,StringComparison.Ordinal));
            Open(With("this.A*this.B"),(restored,value)=>{
                Assert.NotEqual(1.524158m,value);
                Assert.True(Assert.Single(restored.Tables).Blocked);
                var issue=Assert.Single(restored.Issues);
                Assert.Equal(("UNSUPPORTED_COMPUTED_GETTER","Total"),(issue.Code,issue.Column));
                Assert.Contains("小数は 20 桁",issue.Difference,StringComparison.Ordinal);
                Assert.Contains("小数 6 桁",issue.Difference,StringComparison.Ordinal);
                Assert.Equal((38,20),((int)Total(restored).Type.Precision!,(int)Total(restored).Type.Scale!));
            });
            Open(With("global::System.Math.Round(this.A*this.B,6,global::System.MidpointRounding.AwayFromZero)"),(restored,value)=>{
                Assert.Equal(1.524158m,value);
                Assert.Empty(restored.Issues);
                Assert.Equal("([A]*[B])",Total(restored).ComputedDefinition);
            });
        }
    }

    /// <summary>ほかの製品へ書く文でも、途中の答えを SQL Server と同じ桁に丸めること。</summary>
    [Fact]
    public void OtherProductsRoundTheIntermediateResult(){
        var catalog=Catalog("(isnull(([M]*((1.0)-[N]))*[Many],(0.0)))",Decimal(38,6));
        var schema=catalog.Schemas.Single();
        catalog=catalog with{Schemas=[schema with{Tables=[..schema.Tables.Select(static table=>table with{Columns=[..table.Columns.Select(static column=>
            column.ComputedDefinition is{} text?column with{ComputedExpression=SqlServerConstraintExpression.ParseComputed(text)}:column)]})]}]};
        NativeTypeSource Types()=>new(catalog,new("","",[],[]));
        var oracle=string.Concat(new OracleWriter(Types()).Table("dbo",catalog.Schemas.Single().Tables.Single()));
        output.WriteLine(oracle);
        Assert.Contains("CAST((\"M\"*(1.0-\"N\")) AS NUMBER(38,6))",oracle,StringComparison.Ordinal);
        var failures=new List<ExportFailure>();
        var mysql=string.Concat(MySqlSchemaScript.Create(catalog,Types(),failures).Tables);
        output.WriteLine(mysql+string.Join("\n",failures));
        Assert.Empty(failures);
        Assert.Contains("CAST((`M`*(1.0-`N`)) AS DECIMAL(38,6))",mysql,StringComparison.Ordinal);
    }

    /// <summary>
    /// smallint どうしの計算は、SQL では答えも smallint で、範囲を超えると止まる(SQL Server 2025 で 8115)。C# も同じ所で止まること。
    /// 止めずに int の答えを返す C# は、理由を出して断ること。
    /// </summary>
    [Theory]
    [InlineData("([Many]*[Many])","smallint",(short)7,(short)49)]
    [InlineData("([Many]*[Many])","smallint",(short)300,null)]
    [InlineData("(([Many]*[Many])*[Id])","int",(short)7,49)]
    [InlineData("(([Many]*[Many])*[Id])","int",(short)300,null)]
    [InlineData("([Many]*(2))","int",(short)30000,60000)]
    [InlineData("(isnull([Many]+[Many],(0)))","smallint",(short)5,(short)10)]
    public void SmallIntegersStopWhereSqlServerStops(string formula,string type,short many,object? expected){
        foreach(var generated in Import(Catalog(formula,new(type=="int"?DatabaseTypeKind.Int32:DatabaseTypeKind.Int16,false,SqlTypeName:type)))){
            if(expected is null){
                var stopped=Assert.Throws<System.Reflection.TargetInvocationException>(()=>Open(generated,static(_,_)=>{},many));
                Assert.IsType<OverflowException>(stopped.InnerException);
                continue;
            }
            Open(generated,(restored,value)=>{
                Assert.Equal(expected,value);
                Assert.Empty(restored.Issues);
                Assert.Equal((type,SqlServerConstraintExpression.ParseComputed(formula)!.ToSql()),(Total(restored).Type.SqlTypeName,Total(restored).ComputedDefinition));
            },many);
        }
        const string narrowed="(short)(this.Many*this.Many)";
        if(formula!="(([Many]*[Many])*[Id])"||expected is null){return;}
        foreach(var generated in Import(Catalog(formula,integer))){
            Assert.Contains(generated.Files,static file=>file.Content.Contains(narrowed,StringComparison.Ordinal));
            Open(generated with{Files=[..generated.Files.Select(static file=>file with{Content=file.Content.Replace(narrowed,"(this.Many*this.Many)",StringComparison.Ordinal)})]},(restored,value)=>{
                Assert.Equal(49,value);
                Assert.Contains("smallint の範囲を超えると止まります",Assert.Single(restored.Issues).Difference,StringComparison.Ordinal);
            });
        }
    }
}
