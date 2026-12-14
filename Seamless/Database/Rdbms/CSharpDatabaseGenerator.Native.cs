using Seamless.Collections;
using System.Text.Json;
using BooleanComparisonType=Microsoft.SqlServer.TransactSql.ScriptDom.BooleanComparisonType;

namespace Seamless.Database.Rdbms;

public static partial class CSharpDatabaseGenerator{
    private static string DatabaseTriggerDeclaration(SqlDatabaseTrigger trigger){
        const string program="global::Seamless.Database.SqlServer.SqlServerTriggerProgram.";
        var body=trigger.Program is{} parsed?$"[{string.Join(",",parsed.Body.Select(Statement))}]":"null";
        var options=new List<string>();
        if(trigger.IsDisabled){options.Add("IsDisabled=true");}
        if(!trigger.UsesAnsiNulls){options.Add("UsesAnsiNulls=false");}
        if(!trigger.UsesQuotedIdentifier){options.Add("UsesQuotedIdentifier=false");}
        return $"new({Literal(trigger.Name)},{body})"+(options.Count==0?"":$"{{{string.Join(",",options)}}}");

        static string Statement(SqlServer.SqlServerTriggerProgram.Statement statement){
            var args=new List<string>{program+"StatementKind."+statement.Kind};
            AppendArray(args,"Steps",statement.Steps,Statement);
            AppendArray(args,"Variables",statement.Variables,Variable);
            AppendArray(args,"Assignments",statement.Assignments,static item=>
                $"new({Literal(item.Name)},{Expression(item.Value)}{(item.XmlModify?",XmlModify:true":"")})");
            AppendArray(args,"Relations",statement.Relations,Relation);
            if(statement.Predicate is{} predicate){args.Add($"Predicate:{Expression(predicate)}");}
            if(statement.Then is{} then){args.Add($"Then:{Statement(then)}");}
            if(statement.Else is{} otherwise){args.Add($"Else:{Statement(otherwise)}");}
            AppendArray(args,"Arguments",statement.Arguments,Expression);
            AppendArray(args,"Columns",statement.Columns,Literal);
            if(statement.SourceLine is{} line){args.Add(FormattableString.Invariant($"SourceLine:{line}"));}
            if(statement.From is{} from){args.Add($"From:{From(from)}");}
            return $"new({string.Join(",",args)})";
        }

        static string Expression(SqlServer.SqlServerTriggerProgram.Expression expression){
            var args=new List<string>{program+"ExpressionKind."+expression.Kind};
            if(expression.Name is{} name){args.Add($"name:{Literal(name)}");}
            if(expression.Qualifier is{} qualifier){args.Add($"qualifier:{Literal(qualifier)}");}
            if(expression.Integer!=0){args.Add(FormattableString.Invariant($"integer:{expression.Integer}"));}
            if(expression.Unicode){args.Add("unicode:true");}
            if(expression.Comparison!=BooleanComparisonType.Equals){
                var comparison=expression.Comparison switch{
                    BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation=>SqlServer.SqlConstraintOperation.NotEqual,
                    BooleanComparisonType.LessThan=>SqlServer.SqlConstraintOperation.Less,
                    BooleanComparisonType.LessThanOrEqualTo=>SqlServer.SqlConstraintOperation.LessOrEqual,
                    BooleanComparisonType.GreaterThan=>SqlServer.SqlConstraintOperation.Greater,
                    BooleanComparisonType.GreaterThanOrEqualTo=>SqlServer.SqlConstraintOperation.GreaterOrEqual,
                    _=>throw new InvalidDataException("DB トリガーの比較演算を C# に変換できません。")
                };
                args.Add("comparison:global::Seamless.Database.SqlServer.SqlConstraintOperation."+comparison);
            }
            AppendArray(args,"operands",expression.Operands,Expression);
            if(expression.Type is{} type){args.Add("type:"+program+"SpecialType."+type);}
            if(expression.Schema is{} schema){args.Add($"schema:{Literal(schema)}");}
            if(expression.Source is{} source){args.Add($"source:{Relation(source)}");}
            if(expression.Distinct){args.Add("distinct:true");}
            return program+$"Value({string.Join(",",args)})";
        }

        static string Variable(SqlServer.SqlServerTriggerProgram.Variable variable){
            if(variable.Special is{} special){return program+$"Local({Literal(variable.Name)},special:{program}SpecialType.{special})";}
            if(!Enum.TryParse<SqlColumnStorage>(variable.Type.ToString(),out var storage)){
                throw new InvalidDataException("DB トリガーの変数の型を C# に変換できません。");
            }
            return program+$"Local({Literal(variable.Name)},global::Seamless.Database.SqlColumnStorage.{storage})";
        }

        static string Relation(SqlServer.SqlServerTriggerProgram.Relation relation)=>
            $"new({Literal(relation.Name)},{Literal(relation.Schema)},{Literal(relation.Alias)})";

        static string From(SqlServer.SqlServerTriggerProgram.FromItem from){
            var args=new List<string>();
            if(from.Table is{} table){args.Add($"Table:{Relation(table)}");}
            if(from.Left is{} left){args.Add($"Left:{From(left)}");}
            if(from.Right is{} right){args.Add($"Right:{From(right)}");}
            if(from.On is{} on){args.Add($"On:{Expression(on)}");}
            return $"new({string.Join(",",args)})";
        }

        static void AppendArray<T>(List<string> args,string name,T[]? items,Func<T,string> format){
            if(items is not null){args.Add($"{name}:[{string.Join(",",items.Select(format))}]");}
        }
    }

    private static string AliasDeclaration(SqlAliasCatalog aliases){
        var types=aliases.Types.Select(type=>
            $"new({Literal(type.Schema)},{Literal(type.Name)},{AliasBaseTypeDeclaration(type.BaseType)})");
        var columns=aliases.Columns.Select(column=>
            $"new({Literal(column.Schema)},{Literal(column.Table)},{Literal(column.Column)},{Literal(column.TypeSchema)},{Literal(column.TypeName)})");
        var tableTypes=aliases.TableTypes is{} tables?$"{{TableTypes=[{string.Join(",",tables.Select(TableTypeDeclaration))}]}}":"";
        return $"new([{string.Join(",",types)}],[{string.Join(",",columns)}]){tableTypes}";
    }

    private static string AliasBaseTypeDeclaration(DatabaseType type){
        const string kind="global::Seamless.Database.Rdbms.DatabaseTypeKind.";
        var arguments=new List<string>{kind+type.Kind,BooleanLiteral(type.IsNullable)};
        if(type.MaximumLength is{} length){arguments.Add(FormattableString.Invariant($"MaximumLength:{length}"));}
        if(type.Precision is{} precision){arguments.Add(FormattableString.Invariant($"Precision:{precision}"));}
        if(type.Scale is{} scale){arguments.Add(FormattableString.Invariant($"Scale:{scale}"));}
        if(type.SqlTypeName is{} sqlType){arguments.Add($"SqlTypeName:{Literal(sqlType)}");}
        if(type.Collation is{} collation){arguments.Add($"Collation:{Literal(collation)}");}
        if(type.SourceMaximumLength is{} storageLength){arguments.Add(FormattableString.Invariant($"SourceMaximumLength:{storageLength}"));}
        if(type.SourcePrecision is{} storagePrecision){arguments.Add(FormattableString.Invariant($"SourcePrecision:{storagePrecision}"));}
        if(type.SourceScale is{} storageScale){arguments.Add(FormattableString.Invariant($"SourceScale:{storageScale}"));}
        if(type.ResultSqlTypeName is{} resultType){arguments.Add($"ResultSqlTypeName:{Literal(resultType)}");}
        if(type.ResultMaximumLength is{} resultLength){arguments.Add(FormattableString.Invariant($"ResultMaximumLength:{resultLength}"));}
        var options=new List<string>();
        if(type.XmlSchemaCollectionSchema is{} schema){options.Add($"XmlSchemaCollectionSchema={Literal(schema)}");}
        if(type.XmlSchemaCollectionName is{} collection){options.Add($"XmlSchemaCollectionName={Literal(collection)}");}
        if(type.IsXmlDocument){options.Add("IsXmlDocument=true");}
        return $"new({string.Join(",",arguments)})"+(options.Count==0?"":$"{{{string.Join(",",options)}}}");
    }

    private static string TableTypeDeclaration(SqlTableTypeDefinition table){
        var shape=table.Shape is{} value?Shape(value):"null";
        var unsupported=table.UnsupportedReason is{} reason?","+Literal(reason):"";
        return $"new({Literal(table.Schema)},{Literal(table.Name)},{shape}{unsupported})";

        static string Shape(SqlTableTypeShape value){
            var columns=value.Columns.Select(column=>{
                var head=FormattableString.Invariant($"new({Literal(column.Name)},{Literal(column.TypeName)},{Literal(column.TypeSchema)},{column.MaximumLength},{column.Precision},{column.Scale},{BooleanLiteral(column.Nullable)},{Literal(column.Collation)}");
                if(column.IdentitySeed is{} seed){head+=$",IdentitySeed:{Literal(seed)}";}
                if(column.IdentityIncrement is{} increment){head+=$",IdentityIncrement:{Literal(increment)}";}
                if(column.Default is{} expression){head+=$",Default:{ConstraintDeclaration(expression)}";}
                return head+")";
            });
            var indexes=value.Indexes.Select(index=>{
                var keys=index.Columns.Select(column=>$"new({Literal(column.Name)},{BooleanLiteral(column.IsDescending)})");
                var bucket=index.BucketCount is{} count?FormattableString.Invariant($"{count}L"):"null";
                return FormattableString.Invariant($"new({index.Kind},{BooleanLiteral(index.PrimaryKey)},{BooleanLiteral(index.Unique)},{Literal(index.Name)},{bucket},[{string.Join(",",keys)}])");
            });
            return $"new({BooleanLiteral(value.MemoryOptimized)},[{string.Join(",",columns)}],[{string.Join(",",indexes)}])";
        }
    }

    private static string ConstraintDeclaration(SqlServer.SqlServerConstraintExpression expression){
        var arguments=new List<string>{"global::Seamless.Database.SqlServer.SqlConstraintOperation."+expression.Operation};
        if(expression.Left is{} left){arguments.Add($"Left:{ConstraintDeclaration(left)}");}
        if(expression.Right is{} right){arguments.Add($"Right:{ConstraintDeclaration(right)}");}
        if(expression.Column is{} column){arguments.Add($"Column:{Literal(column)}");}
        if(expression.Integer is{} integer){arguments.Add(FormattableString.Invariant($"Integer:{integer}"));}
        if(expression.Literal is{} literal){arguments.Add($"Literal:{Literal(literal)}");}
        if(expression.Unicode){arguments.Add("Unicode:true");}
        if(expression.SequenceSchema is{} schema){arguments.Add($"SequenceSchema:{Literal(schema)}");}
        if(expression.SequenceName is{} sequence){arguments.Add($"SequenceName:{Literal(sequence)}");}
        if(expression.Alternative is{} otherwise){arguments.Add($"Alternative:{ConstraintDeclaration(otherwise)}");}
        if(expression.Arguments is{} operands){arguments.Add($"Arguments:[{string.Join(",",operands.Select(ConstraintDeclaration))}]");}
        if(expression.FunctionSchema is{} functionSchema){arguments.Add($"FunctionSchema:{Literal(functionSchema)}");}
        if(expression.FunctionName is{} function){arguments.Add($"FunctionName:{Literal(function)}");}
        return $"new({string.Join(",",arguments)})";
    }

    private static string SecurityPolicyDeclaration(SqlSecurityPolicy policy){
        var predicates=policy.Predicates.Select(predicate=>{
            var call=predicate.Call is{} function
                ?$"new({Literal(function.Schema)},{Literal(function.Function)},[{string.Join(",",function.Columns.Select(Literal))}])"
                :"null";
            return $"new({Literal(predicate.Schema)},{Literal(predicate.Table)},{call},{BooleanLiteral(predicate.BlocksWrite)},{Literal(predicate.Operation)})";
        });
        return $"new({Literal(policy.Schema)},{Literal(policy.Name)},{BooleanLiteral(policy.IsEnabled)},{BooleanLiteral(policy.IsSchemaBound)},"+
            $"{BooleanLiteral(policy.NotForReplication)},[{string.Join(",",predicates)}])";
    }

    private static string DatabaseSecurityDeclaration(SqlDatabaseSecurity security){
        var principals=security.Principals.Select(principal=>
            $"new({Literal(principal.Name)},{Literal(principal.Type)},{Literal(principal.Authentication)},{Literal(principal.Owner)},{Literal(principal.DefaultSchema)})");
        var memberships=security.Memberships.Select(membership=>
            $"new({Literal(membership.Role)},{Literal(membership.Member)},{BooleanLiteral(membership.IsFixedRole)})");
        var permissions=security.Permissions.Select(permission=>
            $"new({Literal(permission.Principal)},{Literal(permission.Grantor)},{Literal(permission.Class)},{Literal(permission.Action)},"+
            $"{Literal(permission.State)},{Literal(permission.Schema)},{Literal(permission.ObjectName)},{Literal(permission.Column)})");
        return $"new([{string.Join(",",principals)}],[{string.Join(",",memberships)}],[{string.Join(",",permissions)}])"+
            (security.Complete?"":"{Complete=false}");
    }

    private static string ColumnEncryptionDeclaration(SqlColumnEncryptionCatalog encryption){
        var masterKeys=encryption.MasterKeys.Select(key=>
            $"new({Literal(key.Name)},{Literal(key.Provider)},{Literal(key.Path)},{BooleanLiteral(key.AllowsEnclave)},{Bytes(key.Signature)})");
        var keys=encryption.Keys.Select(key=>{
            var values=key.Values.Select(value=>$"new({Literal(value.MasterKey)},{Literal(value.Algorithm)},{Bytes(value.Value)})");
            return $"new({Literal(key.Name)},[{string.Join(",",values)}])";
        });
        var columns=encryption.Columns.Select(column=>
            $"new({Literal(column.Schema)},{Literal(column.Table)},{Literal(column.Name)},{Literal(column.Key)},{column.EncryptionType},"+
            $"{Literal(column.Algorithm)},{Literal(column.Type)},{column.Length},{column.Precision},{column.Scale},{Literal(column.Collation)},{BooleanLiteral(column.IsNullable)})");
        return $"new([{string.Join(",",masterKeys)}],[{string.Join(",",keys)}],[{string.Join(",",columns)}])";

        static string Bytes(byte[]? data)=>data is null?"null":"["+string.Join(",",data.Select(static value=>$"0x{value:X2}"))+"]";
    }

    private static string BooleanLiteral(bool value)=>value?"true":"false";

    private static string FullTextDeclaration(SqlFullTextCatalog fullText){
        var catalogs=fullText.Catalogs.Select(catalog=>
            $"new({Literal(catalog.Name)},{Bool(catalog.IsDefault)},{Bool(catalog.AccentSensitive)},{Literal(catalog.Owner)})");
        var indexes=fullText.Indexes.Select(index=>{
            var columns=index.Columns.Select(column=>
                $"new({Literal(column.Name)},{Number(column.Language)},{Literal(column.TypeColumn)},{Bool(column.StatisticalSemantics)})");
            return $"new({Literal(index.Schema)},{Literal(index.Table)},{Literal(index.Catalog)},{Literal(index.KeyIndex)},"+
                $"{Literal(index.Tracking)},{Bool(index.Enabled)},{Number(index.StopListId)},{Literal(index.StopList)},{Literal(index.PropertyList)},"+
                $"{Literal(index.Filegroup)},{Bool(index.IsView)},[{string.Join(",",columns)}],{Number(index.IndexVersion)})";
        });
        return $"new([{string.Join(",\n",catalogs)}],[{string.Join(",\n",indexes)}],{Number(fullText.DefaultIndexVersion)})";

        static string Bool(bool value)=>value?"true":"false";
        static string Number(int? value)=>value?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??"null";
    }

    private static string SequenceDeclaration(SqlSequenceDefinition sequence){
        var options=sequence.Options is{} value
            ?$"new({Literal(value.TypeName)},{Literal(value.TypeSchema)},{value.Precision},{Literal(value.Start)},{Literal(value.Increment)},{Literal(value.Minimum)},{Literal(value.Maximum)},{Bool(value.Cycle)},{Bool(value.Cache)},{value.CacheSize?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)??"null"})"
            :"null";
        var position=sequence.Position is{} point?$"new({Literal(point.Current)},{Literal(point.Last)},{Bool(point.Exhausted)})":"null";
        return $"new({Literal(sequence.Schema)},{Literal(sequence.Name)},{options},{position})";

        static string Bool(bool value)=>value?"true":"false";
    }

    private static string TableRuleDeclarations(string features){
        using var json=JsonDocument.Parse(features);
        return Value(json.RootElement);

        static string Value(JsonElement value)=>value.ValueKind switch{
            JsonValueKind.Null=>"(object?)null",
            JsonValueKind.String=>Literal(value.GetString()),
            JsonValueKind.True=>"true",
            JsonValueKind.False=>"false",
            JsonValueKind.Number=>value.TryGetInt32(out _)?value.GetRawText()
                :value.TryGetInt64(out _)?value.GetRawText()+"L"
                :value.TryGetDecimal(out var number)?number.ToString(global::System.Globalization.CultureInfo.InvariantCulture)+"m"
                :value.GetRawText()+"d",
            JsonValueKind.Array=>"new object?[]{"+string.Join(",",value.EnumerateArray().Select(Value))+"}",
            JsonValueKind.Object=>Object(value),
            _=>throw new InvalidDataException("表の定義を C# へ変換できません。")
        };

        static string Object(JsonElement value){
            var properties=value.EnumerateObject().ToArray();
            return properties.Length==0?"new object()"
                :"new{"+string.Join(",",properties.Select(property=>CSharpIdentifier.Normalize(property.Name)+"="+Value(property.Value)))+"}";
        }
    }

    private static string?PreservedTableFeatures(TableCatalog table,bool editableDefaults,IReadOnlyDictionary<string,string> checks,
        IReadOnlyDictionary<string,string> triggers,IReadOnlyDictionary<string,SqlServer.AuthoredSqlTrigger> authoredTriggers){
        var features=new List<object>();
        foreach(var column in table.Columns){
            if(column.IsIdentity&&!editableDefaults){features.Add(new{Kind="Identity",column.Name,column.IdentitySeed,column.IdentityIncrement,column.InitialIdentityValue,column.IsIdentityNotForReplication});}
            if(column.DefaultDefinition is{} defaultSql&&!(editableDefaults&&SqlServer.SqlServerImportedDefaults.CanApply(column))){
                var expression=column.DefaultExpression??SqlServer.SqlServerConstraintExpression.Parse(defaultSql,check:false);
                if(expression is not null){
                    features.Add(new{Kind="DefaultExpression",column.Name,Expression=expression,column.DefaultConstraintName,column.IsDefaultSystemNamed});
                }
                else{features.Add(new{Kind="Default",column.Name,column.DefaultDefinition,column.DefaultConstraintName});}
            }
            if(!editableDefaults&&column.ComputedDefinition is{} computedSql){
                var expression=column.ComputedExpression??SqlServer.SqlServerConstraintExpression.ParseComputed(computedSql);
                if(expression is not null){features.Add(new{Kind="ComputedExpression",column.Name,Expression=expression,column.IsComputedPersisted});}
                else{features.Add(new{Kind="Computed",column.Name,column.ComputedDefinition,column.IsComputedPersisted});}
            }
        }
        foreach(var check in table.CheckConstraints){
            if(checks.ContainsKey(check.Name)){continue;}
            var expression=check.Expression??SqlServer.SqlServerConstraintExpression.Parse(check.Definition,check:true);
            if(expression is not null){
                features.Add(new{Kind="CheckExpression",check.Name,Expression=expression,check.IsDisabled,check.IsSystemNamed,check.ParentColumn,check.IsNotTrusted});
            }else{features.Add(new{Kind="Check",Definition=check});}
        }
        foreach(var trigger in table.Triggers){
            if(!authoredTriggers.ContainsKey(trigger.Name)&&!triggers.ContainsKey(trigger.Name)){
                features.Add(new{Kind="Trigger",Definition=new{trigger.Name,trigger.IsInsteadOf,trigger.IsDisabled,trigger.Program}});
            }
        }
        if(table.AdditionalIndexes is{} indexes){
            var retained=indexes.Where(static index=>!CanDeclareIndex(index)).ToArray();
            if(retained.Length>0){features.Add(new{Kind="AdditionalIndexes",Definition=retained});}
        }
        if(table.MemoryOptimized is{} memory){features.Add(new{Kind="MemoryOptimized",Definition=memory});}
        if(features.Count==0){return null;}
        return global::System.Text.Json.JsonSerializer.Serialize(features);
    }

    private static bool CanDeclareIndex(SqlAdditionalIndex index)=>
        index is{UnsupportedReason:null,Definition:{} definition}&&Enum.IsDefined(definition.Kind);

    private static bool CanDeriveSecondaryIndex(SqlAdditionalIndex index)=>index is{
        UnsupportedReason:null,
        Definition:{
            Kind:SqlAdditionalIndexKind.Nonclustered,Keys.Length:>0,IncludedColumns.Length:0,
            Options:{FillFactor:0,PadIndex:false,IgnoreDuplicateKeys:false,AllowRowLocks:true,AllowPageLocks:true}
        }
    };

    private static bool CanDerivePrimaryKey(SchemaCatalog schema,TableCatalog table,PrimaryKeyCatalog key,bool managedImport){
        var defaultName="PK_"+table.Name;
        if(!managedImport){
            return key.Name==defaultName&&!key.IsSystemNamed&&key.IndexType is null&&key.Compression is null&&
                key.Columns.All(static column=>!column.IsDescending);
        }
        var conventionalName=key.Name==defaultName+"_"+string.Join("_",key.Columns.Select(static column=>column.Name))
            &&!PrimaryKeyNameTaken(schema,table,defaultName);
        return (key.IsSystemNamed||key.Name==defaultName||conventionalName)&&key.IndexType is null or 1&&key.Compression is null&&
            key.Columns.All(static column=>!column.IsDescending);
    }

    private static bool PrimaryKeyNameTaken(SchemaCatalog schema,TableCatalog table,string name){
        return schema.Views.Any(view=>Matches(view.Name))||schema.Routines.Any(routine=>Matches(routine.Name))
            ||schema.Tables.Any(candidate=>Matches(candidate.Name)||Matches(candidate.PrimaryKey?.Name)
                ||candidate.Columns.Any(column=>Matches(column.DefaultConstraintName))
                ||candidate.UniqueKeys.Any(key=>Matches(key.Name))||candidate.ForeignKeys.Any(key=>Matches(key.Name))
                ||candidate.CheckConstraints.Any(check=>Matches(check.Name))||candidate.Triggers.Any(trigger=>Matches(trigger.Name)))
            ||table.SecondaryIndexes.Any(index=>Matches(index.Name))
            ||(table.AdditionalIndexes??[]).Any(index=>Matches(index.Name));

        bool Matches(string? candidate)=>string.Equals(name,candidate,StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>新世代向けのネイティブ保存型を選択する。既存世代の保存形式は変更しない。</summary>
    public static GeneratedDatabase GenerateNative(DatabaseCatalog catalog,NativeGenerationOptions?options=null){
        ArgumentNullException.ThrowIfNull(catalog);options??=new();
        if(options.InlineTextByteLimit<0||options.InlineTextByteLimit>512||options.InlineRecordByteLimit<0){throw new ArgumentOutOfRangeException(nameof(options));}
        var schemas=catalog.Schemas.Select(schema=>new SchemaCatalog(schema.Name,schema.Tables.Select(table=>{
            long bytes=table.Columns.Sum(c=>NativeSize(c.Type));
            var columns=table.Columns.Select(column=>{
                var type=column.Type;
                if(type.Kind!=DatabaseTypeKind.String||type.RuntimeType is not null||type.MaximumLength is not >0){return column;}
                var capacity=Buffer(type.MaximumLength.Value);
                if(capacity is null){return column;}
                var bufferLength=capacity.Value.Length;
                var size=bufferLength*2+4;
                if(type.IsNullable){size+=4;}
                var next=bytes-IntPtr.Size+size;
                if(bufferLength*2>options.InlineTextByteLimit||next>options.InlineRecordByteLimit){return column;}
                bytes=next;
                return column with{Type=type with{RuntimeType=capacity.Value.Type}};
            }).ToArray();
            return new TableCatalog(table.Name,columns,table.PrimaryKey,table.UniqueKeys,table.ForeignKeys,table.CheckConstraints,table.Triggers){
                CreateDate=table.CreateDate,SecondaryIndexes=table.SecondaryIndexes,TemporalPeriod=table.TemporalPeriod,
                AdditionalIndexes=table.AdditionalIndexes,MemoryOptimized=table.MemoryOptimized
            };
        }).ToArray(),schema.Views,schema.Routines)).ToArray();
        var native=new DatabaseCatalog(catalog.Name,schemas,catalog.DefaultCollation);
        return Generate(native,preserveSqlRows:true,executableViews:false,runtimeSql:false,collectible:false);
    }

    private static (int Length,Type Type)?Buffer(int length){
        if(length<=16){return(16,typeof(FixedText<TextBuffer16>));}
        if(length<=32){return(32,typeof(FixedText<TextBuffer32>));}
        if(length<=64){return(64,typeof(FixedText<TextBuffer64>));}
        if(length<=128){return(128,typeof(FixedText<TextBuffer128>));}
        if(length<=256){return(256,typeof(FixedText<TextBuffer256>));}
        return null;
    }

    private static long NativeSize(DatabaseType type){
        if(type.Kind is DatabaseTypeKind.String or DatabaseTypeKind.Xml or DatabaseTypeKind.Binary or DatabaseTypeKind.Object){return IntPtr.Size;}
        return 16;
    }

    private static string RuntimeTypeName(Type type){
        if(!type.IsGenericType){return "global::"+type.FullName!.Replace('+','.');}
        var name=type.GetGenericTypeDefinition().FullName!;name=name[..name.IndexOf('`')].Replace('+','.');
        return "global::"+name+"<"+string.Join(",",type.GetGenericArguments().Select(RuntimeTypeName))+">";
    }
}
