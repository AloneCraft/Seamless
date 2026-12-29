using Microsoft.CodeAnalysis.CSharp;

namespace Shared.Database.Generation;

/// <summary>
/// 行と値を JSON と読み書きする、型付きのコードを作る。列の並びと型はコンパイル時に決まるので、生成したコードは型を調べず、値を object で運ばない。
/// 同じ型の読み書きは1つだけ作り、入れ子の型からも呼ぶ。
/// </summary>
internal sealed class DatabaseRowAccessGeneration(IReadOnlyDictionary<ITypeSymbol,string> declaredKeys){
    private const string Values="global::Seamless.Database.RowValues";
    private const string Writer="global::System.Text.Json.Utf8JsonWriter";
    private const string Element="global::System.Text.Json.JsonElement";
    // 組は (int A,int B) ではなく ValueTuple<int,int> と書く。項目を Item1 で読み、new で作るため。
    private static readonly SymbolDisplayFormat TypeFormat=SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
        SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers|SymbolDisplayMiscellaneousOptions.UseSpecialTypes
        |SymbolDisplayMiscellaneousOptions.ExpandValueTuple|SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private static readonly SymbolDisplayFormat PlainFormat=SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
        SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers|SymbolDisplayMiscellaneousOptions.UseSpecialTypes|SymbolDisplayMiscellaneousOptions.ExpandValueTuple);

    private readonly StringBuilder members=new();
    private readonly Dictionary<string,int> writers=new(StringComparer.Ordinal);
    private readonly Dictionary<string,int> readers=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> entries=new(StringComparer.Ordinal);
    private int names;

    /// <summary>これまでに頼まれた型の、読み書きのコード。</summary>
    public string Members=>this.members.ToString();

    internal static string Name(ITypeSymbol type)=>type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(PlainFormat);
    private static string Declared(ITypeSymbol type)=>type.ToDisplayString(TypeFormat);
    private static string Literal(string value)=>SymbolDisplay.FormatLiteral(value,true);
    private string Next(string prefix)=>prefix+this.names++;

    /// <summary>行・キー・値の型の IRowIO を作り、その型の名前を返す。</summary>
    public string Entry(ITypeSymbol type)=>this.Entry(Name(type),this.Shape(type),
        (value,use)=>this.Write(type,value,"0",use),element=>this.Read(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated),element,"0"));

    /// <summary>行から生成するキーの IRowIO。キーの型そのものは、この回の解析ではまだ見えない。</summary>
    public string KeyEntry(INamedTypeSymbol record){
        var shape=KeyShape(record,this.declaredKeys[record]);
        return this.Entry(shape.Type,shape,(value,use)=>this.WriteShape(shape,value,"0",use),element=>this.ReadShape(shape,element,"0"));
    }

    private readonly IReadOnlyDictionary<ITypeSymbol,string> declaredKeys=declaredKeys;

    /// <summary>子の行の列から、参照先のキーを作る式。列の型が合わないなど、作れないときは null。実行時の検査が理由を知らせる。</summary>
    public string? ReferenceKey(INamedTypeSymbol child,INamedTypeSymbol parent,ITypeSymbol? parentKey,IReadOnlyList<(string Column,string ReferencedColumn)> columns){
        var shape=this.declaredKeys.TryGetValue(parent,out var generated)?KeyShape(parent,generated):parentKey is null?null:this.Shape(parentKey);
        if(shape is null||shape.Inputs.Length!=columns.Count||shape.Inputs.Any(static input=>input.Assign is not null)){return null;}
        var checks=new List<string>();
        for(var index=0;index<shape.Inputs.Length;index++){
            var target=shape.Inputs[index].Member;
            var name=columns.FirstOrDefault(pair=>string.Equals(pair.ReferencedColumn,target.Name,StringComparison.OrdinalIgnoreCase)).Column;
            var column=name is null?null:child.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault(static property=>!property.IsStatic);
            if(column is null){return null;}
            var type=column.Type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable?nullable.TypeArguments[0]:column.Type;
            if(!SymbolEqualityComparer.Default.Equals(type,target.Type)){return null;}
            checks.Add($"row.@{column.Name} is {{}} v{index}");
        }
        return $"static row=>{string.Join("&&",checks)}?{shape.Create("v")}:null";
    }

    /// <summary>問い合わせの結果の型を書く処理(QueryValues)を作る式。</summary>
    public string ResultWriter(ITypeSymbol type)=>$"new global::Seamless.Database.QueryValues<{Name(type)}>([{Columns(this.Shape(type))}],__QueryValues.{this.Statement(type)})";
    private string Statement(ITypeSymbol type){
        if(!this.entries.TryGetValue("write|"+Name(type),out var name)){
            name=this.Next("O");
            this.entries.Add("write|"+Name(type),name);
            var body=this.Write(type,"value","0",Use.Shown);
            this.members.AppendLine($"        internal static void {name}({Writer} writer,{Name(type)} value){{{body}}}");
        }
        return name;
    }
    /// <summary>問い合わせの引数を読む処理を作る。</summary>
    public string ArgumentReader(ITypeSymbol type){
        var key="read|"+Declared(type);
        if(!this.entries.TryGetValue(key,out var name)){
            name=this.Next("I");
            this.entries.Add(key,name);
            var body=this.Read(type,"value","0");
            this.members.AppendLine($"        internal static object? {name}({Element} value)=>{body};");
        }
        return "__QueryValues."+name;
    }
    private static string Columns(RowShape? shape)=>string.Join(",",(shape?.Members??[]).Where(static member=>!member.Hidden).Select(member=>
        $"new({Literal(member.Json)},typeof({Name(member.Type)}).ToString(),{(member.Json==member.Name?"null":Literal(member.Name))},{(AllowsNull(member.Type)?"true":"false")})"));

    private string Entry(string type,RowShape? shape,Func<string,Use,string> write,Func<string,string> read){
        if(this.entries.TryGetValue(type,out var existing)){return existing;}
        var name=this.Next("IO");
        this.entries.Add(type,name);
        var columns=Columns(shape);
        // 共有する読み書きは同じ場所へ書き出されるので、この型を書き始める前に作り終える。
        var (shown,stamp,stored)=(write("value",Use.Shown),write("value",Use.Stamp),write("value",Use.Stored));
        var reading=read("value");
        this.members.AppendLine($"        internal readonly struct {name}:global::Seamless.Database.IRowIO<{type}>{{");
        this.members.AppendLine($"            private static readonly global::Seamless.Database.RowFieldInfo[] columns=[{columns}];");
        this.members.AppendLine("            public static global::Seamless.Database.RowFieldInfo[] Columns=>columns;");
        this.members.AppendLine($"            public static void Write({Writer} writer,{type} value){{{shown}}}");
        this.members.AppendLine($"            public static void WriteStamp({Writer} writer,{type} value){{{stamp}}}");
        this.members.AppendLine($"            public static void WriteStored({Writer} writer,{type} value){{{stored}}}");
        this.members.AppendLine($"            public static {type} Read({Element} value)=>{reading};");
        this.members.AppendLine("        }");
        return name;
    }

    private static bool AllowsNull(ITypeSymbol type)=>type.IsValueType
        ?type.OriginalDefinition.SpecialType==SpecialType.System_Nullable_T
        :type.NullableAnnotation!=NullableAnnotation.NotAnnotated;

    private sealed record Member(string Name,string Json,ITypeSymbol Type,bool Hidden=false);
    /// <param name="Type">読み書きのコードを共有する単位。</param>
    /// <param name="Declared">C# に書く型の名前。</param>
    /// <param name="Members">書き出す項目。</param>
    /// <param name="Inputs">読み取る項目。</param>
    /// <param name="Create">項目の変数(無い項目は null)から、値を作る文を作る。</param>
    private sealed record RowShape(string Type,string Declared,bool IsReference,Member[] Members,Input[] Inputs,Func<string,string> Create);
    /// <summary>読み取る項目。Fallback は入力が無いときの値で、null なら入力が要る。Assign は作った後に入れる文。</summary>
    private sealed record Input(Member Member,string? Fallback,Func<string,string,string>? Assign);

    /// <summary>書き出す項目の選び方。Shown は画面に出す項目、Stamp は隠した項目も含む全部、Stored は読み戻せる項目だけ。</summary>
    private enum Use{Shown,Stamp,Stored}
    private static IEnumerable<Member> Select(RowShape shape,Use use)=>use switch{
        Use.Shown=>shape.Members.Where(static member=>!member.Hidden),
        Use.Stamp=>shape.Members,
        _=>shape.Members.Where(member=>shape.Inputs.Any(input=>input.Member.Json==member.Json))
    };
    /// <summary>選び方で書き出す項目が変わるか。変わらない型は、同じコードを使う。</summary>
    private bool Varies(RowShape shape,HashSet<string> visited)=>visited.Add(shape.Type)&&(shape.Members.Any(static member=>member.Hidden)
        ||shape.Members.Any(member=>shape.Inputs.All(input=>input.Member.Json!=member.Json))||shape.Members.Any(member=>this.Varies(member.Type,visited)));
    private bool Varies(ITypeSymbol type,HashSet<string> visited){
        if(type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){return this.Varies(nullable.TypeArguments[0],visited);}
        if(ScalarWrite(type,"") is not null||type.TypeKind==TypeKind.Enum){return false;}
        if(this.Shape(type) is{} shape){return this.Varies(shape,visited);}
        return Dictionary(type) is{} pair?this.Varies(pair.Value,visited):Sequence(type) is{} item&&this.Varies(item,visited);
    }

    // ---- 値を書く文 ----
    private string Write(ITypeSymbol type,string value,string depth,Use use){
        if(type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){
            var item=this.Next("item");
            return $"if({value} is {{}} {item}){{{this.Write(nullable.TypeArguments[0],item,depth,use)}}}else{{writer.WriteNullValue();}}";
        }
        if(ScalarWrite(type,value) is{} scalar){return scalar;}
        if(type.TypeKind==TypeKind.Enum){
            var number=((INamedTypeSymbol)type).EnumUnderlyingType!.SpecialType==SpecialType.System_UInt64?"ulong":"long";
            return $"writer.WriteNumberValue(({number}){value});";
        }
        return this.WriteComplex(type,value,depth,this.Varies(type,new(StringComparer.Ordinal))?use:Use.Shown);
    }

    private static string? ScalarWrite(ITypeSymbol type,string value){
        switch(type.SpecialType){
            case SpecialType.System_Boolean:return $"writer.WriteBooleanValue({value});";
            case SpecialType.System_String:case SpecialType.System_DateTime:return $"writer.WriteStringValue({value});";
            case SpecialType.System_Char:return $"writer.WriteStringValue({value}.ToString());";
            case SpecialType.System_SByte:case SpecialType.System_Byte:case SpecialType.System_Int16:case SpecialType.System_UInt16:case SpecialType.System_Int32:
            case SpecialType.System_UInt32:case SpecialType.System_Int64:case SpecialType.System_UInt64:case SpecialType.System_Single:case SpecialType.System_Double:
            case SpecialType.System_Decimal:return $"writer.WriteNumberValue({value});";
        }
        if(IsBytes(type)){return $"{Values}.WriteBytes(writer,{value});";}
        return Library(type) switch{
            "Guid" or "DateTimeOffset"=>$"writer.WriteStringValue({value});",
            "XmlContent"=>$"{Values}.Write(writer,{value}.Value);",
            "HierarchyId" or "Geometry" or "Geography"=>$"{Values}.Write{Library(type)}(writer,{value});",
            null=>null,
            _=>$"{Values}.Write(writer,{value});"
        };
    }

    /// <summary>SQL の処理系や外の DB から受け取った値(object)を、列の型の値へ変える式。</summary>
    internal static string FromSql(ITypeSymbol type,string value){
        const string convert="global::Seamless.Database.SqlRowValues.";
        if(type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){
            return $"({value} is null?null:({Name(type)}){FromSql(nullable.TypeArguments[0],value)})";
        }
        if(type.SpecialType is >=SpecialType.System_Boolean and <=SpecialType.System_Double or SpecialType.System_DateTime){
            return convert+"To"+type.SpecialType.ToString().Substring("System_".Length)+"("+value+")";
        }
        return Library(type) switch{
            "Guid" or "DateOnly" or "TimeOnly" or "Bit" or "Money" or "SmallMoney" or "Xml" or "HierarchyId" or "Geometry" or "Geography"=>convert+"To"+Library(type)+"("+value+")",
            "FixedDecimal"=>convert+"ToFixedDecimal<"+Name(((INamedTypeSymbol)type).TypeArguments[0])+">("+value+")",
            "XmlContent"=>$"({value} is {Name(type)}?({Name(type)}){value}:new {Name(type)}({convert}ToXml({value})))",
            _=>convert+"Same<"+Name(type)+">("+value+")"
        };
    }

    private static bool IsBytes(ITypeSymbol type)=>type is IArrayTypeSymbol{Rank:1,ElementType.SpecialType:SpecialType.System_Byte};

    // RowValues が読み書きを持つ、C# の組込みではない型。読む関数の名前の後ろ半分を返す。
    private static string? Library(ITypeSymbol type)=>type is not INamedTypeSymbol named?null:(named.ContainingNamespace?.ToDisplayString(),named.Name,named.Arity) switch{
        ("System","Guid" or "DateTimeOffset" or "DateOnly" or "TimeOnly" or "TimeSpan" or "Half" or "Int128" or "UInt128",0)=>named.Name,
        ("Seamless.Database.SqlServer.Types","Bit" or "Money" or "SmallMoney",0)=>named.Name,
        ("Seamless.Database.SqlServer.Types","FixedDecimal",1)=>"FixedDecimal",
        ("Seamless.Database","SqlXmlValue",0)=>"Xml",
        ("Seamless.Database","SqlXmlContent" or "SqlXmlDocument",1)=>"XmlContent",
        ("Microsoft.SqlServer.Types","SqlHierarchyId" or "SqlGeometry" or "SqlGeography",0)=>named.Name.Substring(3),
        _=>null
    };

    private string WriteComplex(ITypeSymbol type,string value,string depth,Use use){
        if(this.Shape(type) is{} shape){return this.WriteShape(shape,value,depth,use);}
        var name=Name(type);
        if(!this.writers.TryGetValue(name+"|"+use,out var id)){
            id=this.names++;
            this.writers.Add(name+"|"+use,id);
            string body;
            if(Dictionary(type) is{} pair){
                var key=pair.Key.SpecialType==SpecialType.System_String?"item.Key":pair.Key.TypeKind==TypeKind.Enum?"item.Key.ToString()":$"{Values}.KeyText(item.Key)";
                body=$"writer.WriteStartObject();var count=0;foreach(var item in value){{{Values}.CheckCount(++count);writer.WritePropertyName({key});var content=item.Value;{this.Write(pair.Value,"content","depth+1",use)}}}writer.WriteEndObject();";
            }else if(Sequence(type) is{} item){
                body=$"writer.WriteStartArray();var count=0;foreach(var item in value){{{Values}.CheckCount(++count);{this.Write(item,"item","depth+1",use)}}}writer.WriteEndArray();";
            }else{
                // 生成器が中身を扱えない型。見えるように文字で出し、入力は断る。
                body="writer.WriteStringValue(value.ToString());";
            }
            var guard=type.IsReferenceType?"if(value is null){writer.WriteNullValue();return;}":string.Empty;
            this.members.AppendLine($"        private static void W{id}({Writer} writer,{name}{(type.IsReferenceType?"?":string.Empty)} value,int depth){{{guard}{Values}.CheckDepth(depth);{body}}}");
        }
        return $"W{id}(writer,{value},{depth});";
    }

    private string WriteShape(RowShape shape,string value,string depth,Use use){
        if(!this.Varies(shape,new(StringComparer.Ordinal))){use=Use.Shown;}
        if(!this.writers.TryGetValue(shape.Type+"|"+use,out var id)){
            id=this.names++;
            this.writers.Add(shape.Type+"|"+use,id);
            var body=new StringBuilder();
            foreach(var member in Select(shape,use)){
                body.Append($"writer.WritePropertyName({Literal(member.Json)}u8);{{var column=value.@{member.Name};{this.Write(member.Type,"column","depth+1",use)}}}");
            }
            var guard=shape.IsReference?"if(value is null){writer.WriteNullValue();return;}":string.Empty;
            this.members.AppendLine($"        private static void W{id}({Writer} writer,{shape.Declared}{(shape.IsReference?"?":string.Empty)} value,int depth){{{guard}{Values}.CheckDepth(depth);writer.WriteStartObject();{body}writer.WriteEndObject();}}");
        }
        return $"W{id}(writer,{value},{depth});";
    }

    // ---- 値を読む式。element は何度読んでもよい変数の名前 ----
    private string Read(ITypeSymbol type,string element,string depth){
        if(type is INamedTypeSymbol{OriginalDefinition.SpecialType:SpecialType.System_Nullable_T} nullable){
            return $"({Values}.IsNull({element})?null:({Name(type)}){this.Read(nullable.TypeArguments[0],element,depth)})";
        }
        var read=this.ReadValue(type,element,depth);
        return type.IsReferenceType&&AllowsNull(type)?$"({Values}.IsNull({element})?null!:{read})":read;
    }

    private string ReadValue(ITypeSymbol type,string element,string depth){
        if(IsBytes(type)){return $"{Values}.ReadBytes({element})";}
        if(type.SpecialType is >=SpecialType.System_Boolean and <=SpecialType.System_String or SpecialType.System_DateTime){
            return $"{Values}.Read{type.SpecialType.ToString().Substring("System_".Length)}({element})";
        }
        if(type.TypeKind==TypeKind.Enum){return $"{Values}.ReadEnum<{Name(type)}>({element})";}
        switch(Library(type)){
            case null:break;
            case "FixedDecimal":return $"{Values}.ReadFixedDecimal<{Name(((INamedTypeSymbol)type).TypeArguments[0])}>({element})";
            case "XmlContent":return $"new {Name(type)}({Values}.ReadXml({element}))";
            case{} library:return $"{Values}.Read{library}({element})";
        }
        if(this.Shape(type) is{} shape){return this.ReadShape(shape,element,depth);}
        var name=Name(type);
        if(!this.readers.TryGetValue(name,out var id)){
            id=this.names++;
            this.readers.Add(name,id);
            var body=$"throw {Values}.Unsupported({Literal(type.ToDisplayString())});";
            if(Dictionary(type) is{} pair&&DictionaryTarget(type,pair) is{} dictionary){
                var key=pair.Key.SpecialType==SpecialType.System_String?"item.Name":pair.Key.TypeKind==TypeKind.Enum
                    ?$"{Values}.ReadEnumKey<{Name(pair.Key)}>(item.Name)":$"{Values}.ReadKey<{Name(pair.Key)}>(item.Name)";
                body=$"if(value.ValueKind!=global::System.Text.Json.JsonValueKind.Object){{throw {Values}.Expected(\"名前と値の組\");}}var result=new {dictionary}();var count=0;"
                    +$"foreach(var item in value.EnumerateObject()){{{Values}.CheckCount(++count);var content=item.Value;result.Add({key},{this.Read(pair.Value,"content","depth+1")});}}return result;";
            }else if(Sequence(type) is{} item&&SequenceResult(type,item) is{} result){
                body=$"if(value.ValueKind!=global::System.Text.Json.JsonValueKind.Array){{throw {Values}.Expected(\"値の並び\");}}var items=new global::System.Collections.Generic.List<{Declared(item)}>();"
                    +$"foreach(var item in value.EnumerateArray()){{{Values}.CheckCount(items.Count+1);items.Add({this.Read(item,"item","depth+1")});}}return {result};";
            }
            this.members.AppendLine($"        private static {name} R{id}({Element} value,int depth){{{Values}.CheckDepth(depth);{body}}}");
        }
        return $"R{id}({element},{depth})";
    }

    private string ReadShape(RowShape shape,string element,string depth){
        if(!this.readers.TryGetValue(shape.Type,out var id)){
            id=this.names++;
            this.readers.Add(shape.Type,id);
            var declare=new StringBuilder();
            var read=new StringBuilder();
            var assign=new StringBuilder();
            for(var index=0;index<shape.Inputs.Length;index++){
                var input=shape.Inputs[index];
                var value=this.Read(input.Member.Type,"e"+index,"depth+1");
                var target=$"v{index}";
                if(input.Assign is{} store){
                    declare.Append($"{Declared(input.Member.Type)} {target}=default!;");
                    read.Append($"if(fields.Has({index})){{var e{index}=fields.Take({index});{target}={value};}}");
                    assign.Append($"if(fields.Has({index})){{{store("result",target)}}}");
                }else{
                    declare.Append($"{Declared(input.Member.Type)} {target}={input.Fallback??"default!"};");
                    var take=$"var e{index}=fields.Take({index});{target}={value};";
                    read.Append(input.Fallback is null?"{"+take+"}":$"if(fields.Has({index})){{{take}}}");
                }
            }
            this.members.AppendLine($"        private static readonly string[] N{id}=[{string.Join(",",shape.Inputs.Select(static input=>Literal(input.Member.Json)))}];");
            this.members.AppendLine($"        private static {shape.Declared} R{id}({Element} value,int depth){{");
            this.members.AppendLine($"            var fields=global::Seamless.Database.RowFields.Read(value,N{id},depth);{declare}");
            this.members.AppendLine($"            try{{{read}}}catch(global::Seamless.Database.RowValueException error)when(error.Column is null){{throw fields.Locate(error);}}");
            this.members.AppendLine($"            var result={shape.Create("v")};{assign}return result;");
            this.members.AppendLine("        }");
        }
        return $"R{id}({element},{depth})";
    }

    // ---- 型の形 ----
    /// <summary>キーの列の宣言から生成した行か。生成したコンストラクターは、先頭にキーの型を取る。</summary>
    private RowShape? Shape(ITypeSymbol type){
        if(type is not INamedTypeSymbol named||type.TypeKind==TypeKind.Enum||ScalarWrite(type,"")is not null){return null;}
        if(this.declaredKeys.TryGetValue(named,out var key)){return DeclaredShape(named,key);}
        // まだ生成していないキーの型を、列の型として書いた場合。
        if(named.TypeKind==TypeKind.Error){
            var written=named.ToDisplayString();
            foreach(var pair in this.declaredKeys){
                var full=pair.Value.Substring("global::".Length).Replace("@","");
                if(full==written||full.EndsWith("."+written,StringComparison.Ordinal)){return KeyShape((INamedTypeSymbol)pair.Key,pair.Value);}
            }
            return null;
        }
        if(named.IsTupleType||named is{Name:"ValueTuple",ContainingNamespace.Name:"System"}){return TupleShape(named.TupleUnderlyingType??named);}
        if(type.TypeKind is not (TypeKind.Class or TypeKind.Struct)||named.IsAbstract||type.SpecialType==SpecialType.System_Object
            ||Dictionary(type) is not null||Sequence(type) is not null){return null;}
        var space=named.ContainingNamespace?.ToDisplayString()??string.Empty;
        if((space=="System"||space.StartsWith("System.",StringComparison.Ordinal))&&named is not{Name:"KeyValuePair"}){return null;}
        return ObjectShape(named);
    }

    private static IPropertySymbol[] Columns(INamedTypeSymbol record)=>record.GetMembers().OfType<IPropertySymbol>()
        .Where(static property=>!property.IsStatic&&!property.IsImplicitlyDeclared&&!DatabaseSchemaGeneration.IsCalculatedGetter(property)).ToArray();

    private static IPropertySymbol[] Keys(IPropertySymbol[] columns)=>
        DatabaseSqlNames.TryOrderKeys(columns,out var keys)&&!keys.IsEmpty?keys.ToArray():columns;

    // キーの型の列には、行の列に付けた属性を写さない。JSON の名前は列の名前だけで決まる。
    private static RowShape KeyShape(INamedTypeSymbol record,string type){
        var keys=Keys(Columns(record)).Select(static key=>new Member(key.Name,CamelCase(key.Name),key.Type)).ToArray();
        return new(type,type,false,keys,[..keys.Select(static key=>new Input(key,null,null))],
            value=>$"new {type}({string.Join(",",keys.Select((_,index)=>value+index))})");
    }

    private static RowShape DeclaredShape(INamedTypeSymbol record,string keyType){
        var columns=Columns(record);
        var keys=Keys(columns);
        var members=record.GetMembers().OfType<IPropertySymbol>().Where(static property=>!property.IsStatic&&!property.IsImplicitlyDeclared
            &&!property.IsIndexer&&property.DeclaredAccessibility==Accessibility.Public).Select(static property=>ToMember(property,property.Type)).ToArray();
        var inputs=columns.Select(static column=>new Input(ToMember(column,column.Type),null,null)).ToArray();
        string Variable(IPropertySymbol column,string value)=>value+Array.IndexOf(columns,column);
        var type=Name(record);
        return new(type,type,false,members,inputs,value=>{
            var arguments=columns.Where(column=>!keys.Contains(column)).Select(column=>Variable(column,value)).ToList();
            arguments.Insert(0,$"new {keyType}({string.Join(",",keys.Select(column=>Variable(column,value)))})");
            return $"new {type}({string.Join(",",arguments)})";
        });
    }

    private static RowShape TupleShape(INamedTypeSymbol tuple){
        var type=Name(tuple);
        var members=tuple.TypeArguments.Select(static (argument,index)=>{
            var name=index==7?"Rest":"Item"+(index+1).ToString(global::System.Globalization.CultureInfo.InvariantCulture);
            return new Member(name,CamelCase(name),argument);
        }).ToArray();
        return new(type,type,false,members,[..members.Select(static member=>new Input(member,null,null))],
            value=>$"new {type}({string.Join(",",members.Select((_,index)=>value+index))})");
    }

    private static RowShape ObjectShape(INamedTypeSymbol type){
        var properties=new List<IPropertySymbol>();
        var fields=new List<IFieldSymbol>();
        for(var current=type;current is not null&&current.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType);current=current.BaseType){
            foreach(var member in current.GetMembers().Where(static member=>!member.IsStatic&&member.DeclaredAccessibility==Accessibility.Public)){
                if(member is IPropertySymbol{IsIndexer:false,GetMethod.DeclaredAccessibility:Accessibility.Public} property&&properties.All(existing=>existing.Name!=property.Name)){properties.Add(property);}
                else if(member is IFieldSymbol{IsImplicitlyDeclared:false} field&&fields.All(existing=>existing.Name!=field.Name)){fields.Add(field);}
            }
        }
        var members=properties.Select(static property=>(Symbol:(ISymbol)property,Member:ToMember(property,property.Type)))
            .Concat(fields.Select(static field=>(Symbol:(ISymbol)field,Member:ToMember(field,field.Type)))).ToArray();
        var constructors=type.InstanceConstructors.Where(static item=>item.DeclaredAccessibility==Accessibility.Public).ToArray();
        var constructor=constructors.FirstOrDefault(static item=>HasAttribute(item,"System.Text.Json.Serialization.JsonConstructorAttribute"))
            ??constructors.OrderByDescending(static item=>item.Parameters.Length).FirstOrDefault();
        var parameters=constructor?.Parameters.ToArray()??[];
        var inputs=new List<Input>();
        var used=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var parameter in parameters){
            var member=members.FirstOrDefault(item=>string.Equals(item.Symbol.Name,parameter.Name,StringComparison.OrdinalIgnoreCase)).Member;
            var json=member?.Json??parameter.Name;
            used.Add(json);
            inputs.Add(new(new(parameter.Name,json,parameter.Type),parameter.HasExplicitDefaultValue?Default(parameter):null,null));
        }
        var record=Name(type);
        var required=new List<string>();
        foreach(var (symbol,member) in members){
            var property=symbol as IPropertySymbol;
            if(property?.IsRequired==true||symbol is IFieldSymbol{IsRequired:true}){required.Add("@"+symbol.Name+"=default!");}
            if(used.Contains(member.Json)){continue;}
            if(symbol is IFieldSymbol{IsReadOnly:false}||property?.SetMethod is{IsInitOnly:false,DeclaredAccessibility:Accessibility.Public}){
                inputs.Add(new(member,null,(target,value)=>$"{target}.@{symbol.Name}={value};"));
            }else if(property?.SetMethod is{IsInitOnly:true,DeclaredAccessibility:Accessibility.Public}&&(type.IsValueType||type.IsRecord)){
                inputs.Add(new(member,null,(target,value)=>$"{target}={target} with{{@{symbol.Name}={value}}};"));
            }
        }
        var creatable=type.IsValueType||constructor is not null;
        var initializer=required.Count==0?string.Empty:"{"+string.Join(",",required)+"}";
        return new(record,record,type.IsReferenceType,[..members.Select(static item=>item.Member)],[..inputs],value=>creatable
            ?$"new {record}({string.Join(",",parameters.Select((_,index)=>value+index))}){initializer}"
            :$"({record}?)null??throw {Values}.Unsupported({Literal(type.ToDisplayString())})");
    }

    private static string Default(IParameterSymbol parameter){
        var type=Name(parameter.Type);
        return parameter.ExplicitDefaultValue is not{} value?"default!":$"({type})({SymbolDisplay.FormatPrimitive(value,quoteStrings:true,useHexadecimalNumbers:false)})";
    }

    private static Member ToMember(ISymbol symbol,ITypeSymbol type)=>new(symbol.Name,JsonName(symbol),type,
        symbol.GetAttributes().Any(static attribute=>attribute.AttributeClass?.ToDisplayString()=="System.Text.Json.Serialization.JsonIgnoreAttribute"
            &&!attribute.NamedArguments.Any(static argument=>argument.Key=="Condition"&&argument.Value.Value is not 1)));
    private static bool HasAttribute(ISymbol symbol,string name)=>symbol.GetAttributes().Any(attribute=>attribute.AttributeClass?.ToDisplayString()==name);
    private static string JsonName(ISymbol symbol)=>symbol.GetAttributes().FirstOrDefault(static attribute=>
        attribute.AttributeClass?.ToDisplayString()=="System.Text.Json.Serialization.JsonPropertyNameAttribute")?.ConstructorArguments[0].Value as string??CamelCase(symbol.Name);

    // System.Text.Json の JsonNamingPolicy.CamelCase と同じ決まり。管理 API の JSON の項目名になるので、変えると互換が切れる。
    internal static string CamelCase(string name){
        if(name.Length==0||!char.IsUpper(name[0])){return name;}
        var letters=name.ToCharArray();
        for(var index=0;index<letters.Length;index++){
            if(index==1&&!char.IsUpper(letters[index])){break;}
            var hasNext=index+1<letters.Length;
            if(index>0&&hasNext&&!char.IsUpper(letters[index+1])){
                if(letters[index+1]==' '){letters[index]=char.ToLowerInvariant(letters[index]);}
                break;
            }
            letters[index]=char.ToLowerInvariant(letters[index]);
        }
        return new string(letters);
    }

    // ---- 集まり ----
    private static IEnumerable<INamedTypeSymbol> Interfaces(ITypeSymbol type)=>
        type is INamedTypeSymbol{TypeKind:TypeKind.Interface} self?type.AllInterfaces.Prepend(self):type.AllInterfaces;
    private static bool Is(INamedTypeSymbol type,string name,int arity)=>type.Name==name&&type.Arity==arity&&type.ContainingNamespace.ToDisplayString()=="System.Collections.Generic";

    private static (ITypeSymbol Key,ITypeSymbol Value)? Dictionary(ITypeSymbol type){
        var contract=Interfaces(type).FirstOrDefault(static item=>Is(item,"IDictionary",2)||Is(item,"IReadOnlyDictionary",2));
        return contract is null?null:(contract.TypeArguments[0],contract.TypeArguments[1]);
    }
    private static string? DictionaryTarget(ITypeSymbol type,(ITypeSymbol Key,ITypeSymbol Value) pair){
        if(type.TypeKind==TypeKind.Interface){return $"global::System.Collections.Generic.Dictionary<{Name(pair.Key)},{Declared(pair.Value)}>";}
        return type is INamedTypeSymbol{IsAbstract:false} named&&named.InstanceConstructors.Any(static item=>item.DeclaredAccessibility==Accessibility.Public&&item.Parameters.IsEmpty)
            &&named.GetMembers("Add").OfType<IMethodSymbol>().Any(static method=>method.DeclaredAccessibility==Accessibility.Public&&method.Parameters.Length==2)?Name(type):null;
    }
    private static ITypeSymbol? Sequence(ITypeSymbol type){
        if(type is IArrayTypeSymbol array){return array.Rank==1?array.ElementType:null;}
        if(type.SpecialType==SpecialType.System_String){return null;}
        return Interfaces(type).FirstOrDefault(static item=>Is(item,"IEnumerable",1))?.TypeArguments[0];
    }
    // コレクション式で作れる型だけを受ける。
    private static string? SequenceResult(ITypeSymbol type,ITypeSymbol item){
        if(type is IArrayTypeSymbol){return "items.ToArray()";}
        if(type is not INamedTypeSymbol named){return null;}
        if(type.TypeKind==TypeKind.Interface){
            return Is(named,"IEnumerable",1)||Is(named,"IReadOnlyCollection",1)||Is(named,"IReadOnlyList",1)||Is(named,"ICollection",1)||Is(named,"IList",1)?"items":null;
        }
        if(named.IsAbstract){return null;}
        var buildable=HasAttribute(named.OriginalDefinition,"System.Runtime.CompilerServices.CollectionBuilderAttribute")
            ||named.InstanceConstructors.Any(static constructor=>constructor.DeclaredAccessibility==Accessibility.Public&&constructor.Parameters.IsEmpty)
                &&named.GetMembers("Add").OfType<IMethodSymbol>().Any(method=>method.DeclaredAccessibility==Accessibility.Public&&method.Parameters.Length==1
                    &&SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type,item));
        return buildable?"[..items]":null;
    }
}
