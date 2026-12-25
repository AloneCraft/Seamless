using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Seamless.Database.SqlTranslation;
using Pg=PgSqlParser;

namespace Seamless.Database.PostgreSql;

internal sealed partial class PlpgsqlTranslator{
    private int savings;

    // ---- 文の並び ----
    /// <summary>並んだ文を訳す。必ずここから抜ける並びなら true。</summary>
    private bool Statements(PlStatement[] statements){
        for(var index=0;index<statements.Length;index++){
            var previous=index-1;
            while(previous>=0&&statements[previous] is PlDiagnostics){previous--;}
            if(this.Statement(statements[index],previous>=0?statements[previous]:null)){return true;}
        }
        return false;
    }
    private bool Statement(PlStatement statement,PlStatement? previous){
        switch(statement){
            case PlBlock block:return this.Block(block);
            case PlAssign assign:this.Assign(assign);return false;
            case PlIf branch:return this.If(branch);
            case PlCase choice:return this.Case(choice);
            case PlLoop loop:return this.Loop(loop);
            case PlForRange loop:this.ForRange(loop);return false;
            case PlForRows loop:this.ForRows(loop);return false;
            case PlExit exit:return this.Exit(exit);
            case PlReturn exit:return this.Return(exit);
            case PlReturnNext row:this.ReturnNext(row);return false;
            case PlReturnQuery query:this.ReturnQuery(query);return false;
            case PlRaise raise:return this.Raise(raise);
            case PlPerform perform:this.Perform(this.Text("SELECT ",perform.Query),perform.Query);return false;
            case PlDiagnostics diagnostics:this.Diagnostics(diagnostics,previous);return false;
            case PlEndTransaction end:this.EndTransaction(end);return false;
            case PlSql sql:this.Sql(sql);return false;
            case PlNull:return false;
            default:throw this.Unsupported(statement.Start,"この文は、変換できません。");
        }
    }
    private bool Block(PlBlock block){
        var isOutermost=ReferenceEquals(block,this.body);
        var target=new Target(block.Label,false,this.savings);
        if(!isOutermost){this.Open("");}
        this.levels.Add(new(block.Label,new(StringComparer.Ordinal)));
        this.targets.Add(target);
        foreach(var declaration in block.Declarations){this.Declare(declaration);}
        var ended=block.Handlers.Length==0?this.Statements(block.Body):this.Protected(block);
        this.targets.RemoveAt(this.targets.Count-1);
        this.levels.RemoveAt(this.levels.Count-1);
        if(!isOutermost){this.Close();}
        this.LeaveTarget(target,ended);
        return ended&&!target.IsLeft;
    }
    // 名前を付けた所の終わり。途中で抜けた道の record の中身も合わせる。
    private void LeaveTarget(Target target,bool ended){
        if(target.IsLeft){this.contents=(ended?target.Exits:target.Exits.Append(this.contents)).Aggregate(Merge);}
        if(target.ExitName is{} name){this.Line(name+":;");}
    }
    private void Declare(PlDeclaration declaration){
        if(this.levels[^1].Variables.ContainsKey(declaration.Name)){throw this.Unsupported(declaration.Start,$"変数 {declaration.Name} を、同じ範囲で2回宣言しています。");}
        if(declaration.IsAlias){
            var original=declaration.Type.Text[0]=='"'?declaration.Type.Text[1..^1].Replace("\"\"","\"",StringComparison.Ordinal):declaration.Type.Text.ToLowerInvariant();
            this.Define(declaration.Name,this.Find([original],declaration.Start).Variable);
            return;
        }
        var text=declaration.Type.Text.Trim();
        if(text.Equals("record",StringComparison.OrdinalIgnoreCase)){
            if(declaration.Value is not null){throw this.Unsupported(declaration.Start,"record の宣言での代入は、変換できません。");}
            var record=new Variable(declaration.Name,null);
            this.records.Add(record);
            this.Define(declaration.Name,record);
            // 繰り返しの中の宣言は、通るたびに空へ戻る。
            this.Line(this.Reset(record));
            this.Contain(record,default);
            return;
        }
        if(this.RowOf(declaration) is{} relation){
            if(declaration.Value is not null){throw this.Unsupported(declaration.Start,"行の変数の宣言での代入は、変換できません。");}
            var fields=relation.Columns.Select(column=>{
                var type=this.ColumnType(column,declaration.Start);
                var local=this.Local(declaration.Name+"_"+column.Name);
                this.Line($"{TypeName(type)} {local}=null;");
                return new Field(column.Name,type,local);
            }).ToArray();
            this.Define(declaration.Name,new(declaration.Name,null){Row=new(fields,"")});
            return;
        }
        {
            var type=this.TypeOf(declaration);
            if(declaration.IsNotNull&&declaration.Value is null){throw this.Unsupported(declaration.Start,$"NOT NULL の変数 {declaration.Name} に、始めの値がありません。");}
            var value=declaration.Value is{} initial?this.Expression(initial,type):"null";
            if(declaration.IsNotNull){value=$"{Support}NotNull({CSharpNames.String(declaration.Name)},{value})";}
            this.DeclareVariable(declaration.Name,type,value,declaration.IsConstant,declaration.IsNotNull);
        }
    }
    // 型を書いた所の名前。引用符も見る。
    private static string[]? NamesOf(string text){
        var parsed=Pg.Parser.ParseExpression(text);
        return parsed is{IsSuccess:true,Value.ColumnRef:{} reference}&&reference.Fields.All(static field=>field.String is not null)?[..reference.Fields.Select(static field=>field.String.Sval)]:null;
    }
    private static string? Without(string text,string suffix){
        var at=text.LastIndexOf('%');
        return at>0&&text[(at+1)..].Trim().Equals(suffix,StringComparison.OrdinalIgnoreCase)?text[..at].Trim():null;
    }
    private CatalogRelation? RowOf(PlDeclaration declaration){
        var text=declaration.Type.Text.Trim();
        var row=Without(text,"rowtype");
        if(row is null&&text.Contains('%')){return null;}
        var names=NamesOf(row??text);
        var relation=names is{Length:<=2}?this.Relation(names.Length==2?names[0]:"",names[^1]):null;
        return relation is null&&row is not null?throw this.Unsupported(declaration.Start,$"{row} は、取り込む表とビューの中にありません。"):relation;
    }
    private CatalogRelation? Relation(string schema,string name)=>
        (schema.Length>0?[schema]:this.header.SearchPath).Select(path=>this.catalog.Find(path,name) is{} found&&found.Schema==path&&found.Name==name?found:null).FirstOrDefault(static found=>found is not null);
    private PgType TypeOf(PlDeclaration declaration){
        var text=declaration.Type.Text.Trim();
        if(Without(text,"type") is{} source){
            var names=NamesOf(source)??throw this.Unsupported(declaration.Start,$"型 {text} を読めません。");
            if(this.Find(names) is{Field:{} field}){return field.Type;}
            var column=names.Length>=2?this.Relation(names.Length>2?names[^3]:"",names[^2])?.Columns.FirstOrDefault(column=>column.Name==names[^1]):null;
            return this.ColumnType(column??throw this.Unsupported(declaration.Start,$"{source} は、取り込む表の列にも、変数にもありません。"),declaration.Start);
        }
        var syntax=this.Text("SELECT NULL::",declaration.Type);
        if(syntax.Query() is not{TargetList:[{ResTarget.Val.TypeCast:{} cast}]}){throw this.Unsupported(declaration.Start,$"型 {text} を読めません。");}
        return new PgBinder(this.catalog,syntax).TypeOf(cast.TypeName);
    }
    private PgType ColumnType(CatalogColumn column,int start)=>IsCoarse(column.Type)?throw this.Unsupported(start,$"列 {column.Name} の型は、秒の小数の桁が6桁より少ないため、同じ丸め方にできません。")
        :PgType.Of(column.Type)??throw this.Unsupported(start,$"列 {column.Name} の型は、式の中で使えません。");

    // ---- 代入 ----
    private (Variable Variable,Field? Field) Find(string[] names,int start)=>this.Find(names)??throw this.Unsupported(start,$"変数 {string.Join(".",names)} が見つかりません。");
    // 代入する先。内側の範囲から探す。
    private (Variable Variable,Field? Field)? Find(string[] names){
        for(var index=this.levels.Count-1;index>=0;index--){
            var level=this.levels[index];
            if(level.Variables.TryGetValue(names[0],out var variable)){return Inside(variable,names[1..]);}
            if(level.Label==names[0]&&names.Length>1&&level.Variables.TryGetValue(names[1],out variable)){return Inside(variable,names[2..]);}
        }
        return null;

        (Variable,Field?)? Inside(Variable variable,string[] rest){
            if(rest.Length==0){return(variable,variable.Value);}
            var shape=variable.Row??(this.contents.GetValueOrDefault(variable) is{IsAssigned:true,Shape:{} known}?known:null);
            if(rest.Length!=1||shape is null){return null;}
            shape.Reads++;
            return shape.Fields.FirstOrDefault(field=>field.Name==rest[0]) is{} found?(variable,found):null;
        }
    }
    private Field Scalar(string[] names,int start){
        var (variable,field)=this.Find(names,start);
        if(variable.IsConstant){throw this.Unsupported(start,$"CONSTANT の変数 {variable.Name} には、代入できません。");}
        return field??throw this.Unsupported(start,$"行の変数 {variable.Name} の全体への代入は、変換できません。");
    }
    private void Assign(PlAssign assign){
        var target=this.Scalar(assign.Target,assign.Start);
        var value=this.Expression(assign.Value,target.Type);
        if(this.Find(assign.Target,assign.Start).Variable is{IsNotNull:true} variable){value=$"{Support}NotNull({CSharpNames.String(variable.Name)},{value})";}
        this.Line($"{target.Code}={value};");
    }
    /// <summary>行の値を変数へ入れる文と、行が無かったときに NULL を入れる文。</summary>
    private (string Store,string Clear,Variable? Record,Shape? Shape) Store(string[][] names,int start,string row,PgBinder binder,BoundSelect source){
        var types=binder.Types(source);
        Field[] fields;
        Variable? record=null;
        Shape? shape=null;
        if(names is [var single]&&this.Find(single,start) is{Field:null,Variable:var whole}){
            if(whole.Row is{} fixedRow){fields=fixedRow.Fields;}
            else{
                record=whole;
                var columns=types.Select((type,index)=>(source.SelectItems[index].Name,Type:type)).ToArray();
                shape=whole.Shapes.FirstOrDefault(known=>known.Fields.Select(static field=>(field.Name,field.Type)).SequenceEqual(columns));
                if(shape is null){
                    var flag=this.Local(whole.Name+"_set");
                    this.hoisted.Append($"    var {flag}=false;\n");
                    shape=new([..columns.Select(column=>{
                        var local=this.Local(whole.Name+"_"+(column.Name=="?column?"?"value":column.Name));
                        this.hoisted.Append($"    {TypeName(column.Type)} {local}=null;\n");
                        return new Field(column.Name,column.Type,local);
                    })],flag);
                    whole.Shapes.Add(shape);
                }
                fields=shape.Fields;
            }
        }else{
            fields=[..names.Select(name=>this.Scalar(name,start))];
            if(names.Any(name=>this.Find(name,start).Variable.IsNotNull)){throw this.Unsupported(start,"NOT NULL の変数へ、行から入れる形は、変換できません。");}
        }
        if(fields.Length!=types.Count){throw this.Unsupported(start,$"変数の数 {fields.Length} と、結果の列の数 {types.Count} が違います。");}
        var store=string.Concat(fields.Select((field,index)=>{
            var code=types.Count==1?row:string.Create(CultureInfo.InvariantCulture,$"{row}.Item{index+1}");
            return $"{field.Code}={this.Code(binder.Cast(new(new BoundLiteral(code,types[index].Descriptor),types[index]),field.Type,-1).Expression,field.Type)};";
        }));
        return(store,string.Concat(fields.Select(static field=>field.Code+"=null;")),record,shape);
    }
    // 行の数を、GET DIAGNOSTICS と FOUND のために残す。
    private void Counted(string call,string? clear=null){
        if(clear is null&&!this.usesCount){
            this.Line(this.usesFound?$"{Found}={call}>0;":call+";");
            return;
        }
        if(!this.usesCount&&!this.usesFound){
            this.Line($"if({call}==0){{{clear}}}");
            return;
        }
        var count=this.usesCount?CountName:this.emitter.Variable("count");
        this.Line($"{(this.usesCount?"":"var ")}{count}={call};");
        if(this.usesFound){this.Line($"{Found}={count}>0;");}
        if(clear is not null){this.Line($"if({count}==0){{{clear}}}");}
    }

    // ---- 分かれ道 ----
    private bool Branches(IEnumerable<(Func<string> Condition,PlStatement[] Body)> branches,PlStatement[]? otherwise,Action? missing){
        var before=this.contents;
        var after=new List<ImmutableDictionary<Variable,Content>>();
        var ended=true;
        var isFirst=true;
        foreach(var (condition,body) in branches){
            this.contents=before;
            var test=condition();
            if(isFirst){this.Open($"if({test})");}
            else{
                this.indent--;
                this.Open($"}}else if({test})");
            }
            isFirst=false;
            Run(()=>this.Statements(body));
        }
        if(otherwise is not null||missing is not null){
            this.contents=before;
            this.indent--;
            this.Open("}else");
            if(otherwise is not null){Run(()=>this.Statements(otherwise));}
            else{missing!();}
        }else{
            ended=false;
            after.Add(before);
        }
        this.Close();
        this.contents=after.Count==0?before:after.Aggregate(Merge);
        return ended;

        void Run(Func<bool> body){
            if(body()){return;}
            ended=false;
            after.Add(this.contents);
        }
    }
    private bool If(PlIf branch)=>this.Branches(branch.Branches.Select(item=>((Func<string>)(()=>this.Condition(item.Condition)),item.Body)),branch.Otherwise,null);
    private bool Case(PlCase choice){
        if(choice.Tested is not{} tested){return this.Branches(choice.Branches.Select(item=>((Func<string>)(()=>this.Condition(item.Values)),item.Body)),choice.Otherwise,Missing);}
        // 比べる値は、1回だけ求める。
        var text=this.Text("SELECT ",tested);
        var binder=this.Binder(text);
        var value=this.Bound(binder,tested,()=>binder.Single(text.Query()));
        var local=this.emitter.Variable("case");
        this.Line($"{TypeName(value.Type)} {local}={this.Code(value.Expression,value.Type)};");
        var name="__case "+local;
        this.temporaries.Add(name,new(new BoundLiteral(Read(local,value.Type),value.Type.Descriptor),value.Type));
        var ended=this.Branches(choice.Branches.Select(item=>((Func<string>)(()=>{
            var list=this.Text($"SELECT \"{name}\" IN (",item.Values,")");
            var inner=this.Binder(list);
            return this.emitter.ConditionResult(this.Bound(inner,item.Values,()=>inner.Test(list.Query())));
        }),item.Body)),choice.Otherwise,Missing);
        this.temporaries.Remove(name);
        return ended;

        void Missing()=>this.Line($"throw {Support}CaseNotFound();");
    }

    // ---- 繰り返し ----
    // 繰り返しの本体。body の前に、行や番号を変数へ入れる。
    private Target LoopBody(int start,string? label,string head,PlStatement[] body,Action? prepare,bool isEndless,ImmutableDictionary<Variable,Content> before,Dictionary<Shape,int> reads){
        var target=new Target(label,true,this.savings);
        this.levels.Add(new(label,new(StringComparer.Ordinal)));
        this.targets.Add(target);
        this.loops++;
        this.Open(head);
        prepare?.Invoke();
        var ended=this.Statements(body);
        var ends=ended?target.Nexts:[..target.Nexts,this.contents];
        if(target.NextName is{} next){this.Line(next+":;");}
        this.Close();
        this.loops--;
        this.targets.RemoveAt(this.targets.Count-1);
        this.levels.RemoveAt(this.levels.Count-1);
        if(ends.Count>0){
            this.contents=ends.Aggregate(Merge);
            this.CheckLoop(start,before,reads);
        }
        // 条件で終わる道、途中で抜ける道、1回も回らない道の中身を合わせる。
        var after=new List<ImmutableDictionary<Variable,Content>>(target.Exits);
        if(!isEndless){after.AddRange([before,..ends]);}
        this.contents=after.Count==0?before:after.Aggregate(Merge);
        return target;
    }
    private bool Loop(PlLoop loop){
        var before=this.contents;
        var reads=this.Reads();
        var target=this.LoopBody(loop.Start,loop.Label,$"while({(loop.Condition is{} condition?this.Condition(condition):"true")})",loop.Body,null,loop.Condition is null,before,reads);
        if(target.ExitName is{} name){this.Line(name+":;");}
        return loop.Condition is null&&!target.IsLeft;
    }
    private void ForRange(PlForRange loop){
        var before=this.contents;
        var reads=this.Reads();
        var bounds=string.Join(",",this.Expression(loop.From,PgType.Int4),this.Expression(loop.To,PgType.Int4),loop.By is{} by?this.Expression(by,PgType.Int4):"1",loop.IsReverse?"true":"false");
        var looped=this.usesFound?this.emitter.Variable("looped"):null;
        if(looped is not null){this.Line($"var {looped}=false;");}
        var value=this.emitter.Variable("value");
        var target=this.LoopBody(loop.Start,loop.Label,$"foreach(var {value} in {Support}Range({bounds}))",loop.Body,()=>{
            if(looped is not null){this.Line(looped+"=true;");}
            this.DeclareVariable(loop.Name,PgType.Int4,value);
        },false,before,reads);
        if(looped is not null){this.Line($"{Found}={looped};");}
        if(target.ExitName is{} name){this.Line(name+":;");}
    }
    private void ForRows(PlForRows loop){
        var before=this.contents;
        var reads=this.Reads();
        var text=this.Text("",loop.Query);
        var binder=this.Binder(text,keepsOrder:true);
        var source=this.Bound(binder,loop.Query,()=>binder.Source(text.Query()));
        var rows=this.emitter.ScalarAssignmentRows(source,inPlace:true);
        var row=this.emitter.Variable("row");
        var (store,clear,record,shape)=this.Store(loop.Targets,loop.Start,row,binder,source);
        var looped=this.emitter.Variable("looped");
        this.Line($"var {looped}=false;");
        // 1行も無ければ、変数は NULL になる。record も、NULL の行が入った物として読める。
        var empty=record is null?before:before.SetItem(record,new(shape,true,false));
        // 行は、本体が表を変えても変わらない。先に全部読む。
        var target=this.LoopBody(loop.Start,loop.Label,$"foreach(var {row} in global::System.Linq.Enumerable.ToArray({rows}))",loop.Body,()=>{
            this.Line(looped+"=true;");
            this.Line(store);
            if(record is not null){
                this.Line(shape!.Flag+"=true;");
                this.Contain(record,new(shape,true,false));
            }
        },false,empty,reads);
        this.Line($"if(!{looped}){{{clear}}}");
        if(record is not null){this.Line(shape!.Flag+"=true;");}
        if(this.usesFound){this.Line($"{Found}={looped};");}
        if(target.ExitName is{} name){this.Line(name+":;");}
    }
    private bool Exit(PlExit exit){
        var word=exit.IsContinue?"CONTINUE":"EXIT";
        var index=this.targets.FindLastIndex(target=>exit.Label is{} label?target.Label==label&&(target.IsLoop||!exit.IsContinue):target.IsLoop);
        if(index<0){throw this.Unsupported(exit.Start,$"{word} の行き先がありません。");}
        var target=this.targets[index];
        if(exit.Condition is{} condition){
            this.Open($"if({this.Condition(condition)})");
            Go();
            this.Close();
            return false;
        }
        Go();
        return true;

        void Go(){
            (exit.IsContinue?target.Nexts:target.Exits).Add(this.contents);
            if(!exit.IsContinue){target.IsLeft=true;}
            if(this.savings>0&&target.Regions==0){this.Line($"{Window}.StopOnError=true;");}
            var innermost=this.targets.FindLastIndex(static item=>item.IsLoop);
            if(index==innermost){
                this.Line(exit.IsContinue?"continue;":"break;");
                return;
            }
            // 飛び越える繰り返しは、少なくとも1回は回っている。
            if(this.usesFound&&this.targets.Skip(index+1).Any(static item=>item.IsLoop)){this.Line(Found+"=true;");}
            var name=exit.IsContinue?target.NextName??=this.emitter.Variable("next"):target.ExitName??=this.emitter.Variable("exit");
            this.Line($"goto {name};");
        }
    }

    // ---- エラーを受ける区間 ----
    private bool Protected(PlBlock block){
        var inside=block.Body.SelectMany(All).ToArray();
        if(inside.Concat(block.Handlers.SelectMany(static handler=>handler.Body).SelectMany(All)).OfType<PlEndTransaction>().FirstOrDefault() is{} end){
            throw this.Unsupported(end.Start,"EXCEPTION のある区間の中の COMMIT と ROLLBACK は、変換できません。");
        }
        if(inside.OfType<PlSql>().FirstOrDefault(static statement=>statement.Kind=="call") is{} call){
            throw this.Unsupported(call.Start,"EXCEPTION のある区間の中の CALL は、失敗したときに、そこまでの書き込みを残せないため、変換できません。");
        }
        // 書き込みのある区間だけ、失敗したときに戻る所を作る。
        var saves=this.isProcedure&&inside.Any(IsWrite);
        if(saves&&this.loops>0){throw this.Unsupported(block.Start,"繰り返しの中の、書き込みと EXCEPTION のある区間は、戻る所の数に上限があるため、変換できません。");}
        var point="point"+(++this.points).ToString(CultureInfo.InvariantCulture);
        if(saves){
            this.Line($"{Window}.SaveTransaction({CSharpNames.String(point)});");
            this.Line($"{Window}.StopOnError=false;");
            this.savings++;
        }
        var seen=new List<ImmutableDictionary<Variable,Content>>{this.contents};
        this.watchers.Add(seen);
        this.regions++;
        this.Open("try");
        var ended=this.Statements(block.Body);
        this.regions--;
        this.watchers.Remove(seen);
        if(saves){
            this.savings--;
            if(!ended&&this.savings==0){this.Line($"{Window}.StopOnError=true;");}
        }
        var after=new List<ImmutableDictionary<Variable,Content>>();
        if(!ended){after.Add(this.contents);}
        foreach(var handler in block.Handlers){
            var error=this.emitter.Variable("error");
            var numbers=handler.Conditions.Contains("others")?"":string.Concat(handler.Conditions.SelectMany(condition=>this.Numbers(condition,handler.Start)).Distinct().Select(static number=>","+number.ToString(CultureInfo.InvariantCulture)));
            this.indent--;
            this.Open($"}}catch(global::System.Exception {error}) when({(this.isProcedure?$"{Window}.CanCatch({error})&&":"")}{Support}Catches({error}{numbers}))");
            this.contents=seen.Aggregate(Merge);
            if(saves){
                this.Line($"{Window}.RollbackTransaction({CSharpNames.String(point)});");
                if(this.savings==0){this.Line($"{Window}.StopOnError=true;");}
            }
            this.handlers++;
            var left=this.Statements(handler.Body);
            this.handlers--;
            if(!left){
                ended=false;
                after.Add(this.contents);
            }
        }
        if(saves&&this.savings==0){
            // どの WHEN にも当たらないエラーは、手続きの全体を取り消す。
            this.indent--;
            this.Open("}catch");
            this.Line($"{Window}.StopOnError=true;");
            this.Line("throw;");
        }
        this.Close();
        if(after.Count>0){this.contents=after.Aggregate(Merge);}
        return ended;
    }
    private int points;
    // 条件の名前か SQLSTATE に当たる、エラーの番号。同じ場面で同じ番号になると確かめた物だけを通す。
    private int[] Numbers(string condition,int start)=>condition switch{
        "division_by_zero" or "22012"=>[8134],
        "unique_violation" or "23505"=>[2601,2627],
        "not_null_violation" or "23502"=>[515],
        "numeric_value_out_of_range" or "22003"=>[8115,220],
        "string_data_right_truncation" or "22001"=>[8152],
        "raise_exception" or "P0001"=>[50000],
        "no_data_found" or "P0002"=>[PlpgsqlFunctions.NoData],
        "too_many_rows" or "P0003"=>[PlpgsqlFunctions.TooMany],
        "case_not_found" or "20000"=>[PlpgsqlFunctions.NoBranch],
        _=>throw this.Unsupported(start,$"エラーの条件 {condition} は、取り込んだ後のエラーと同じ物だけに当てられないため、変換できません。")
    };

    // ---- 終わりと通知 ----
    private bool Return(PlReturn exit){
        if(this.savings>0){this.Line($"{Window}.StopOnError=true;");}
        if(this.isProcedure){
            if(exit.Value is not null){throw this.Unsupported(exit.Start,"手続きの RETURN には、値を書けません。");}
            this.Leave();
            return true;
        }
        if(this.rowType is not null){
            if(exit.Value is not null){throw this.Unsupported(exit.Start,"行を返す関数の RETURN には、値を書けません。");}
            this.Line(ReturnRows);
            return true;
        }
        if(exit.Value is not{} value){throw this.Unsupported(exit.Start,"RETURN に値がありません。");}
        var result=this.Expression(value,this.TypeOf(this.routine.ReturnType!,"戻り値"));
        if(this.routine.ReturnType!.RuntimeType==typeof(SqlServer.Types.Bit)){
            const string bit="global::Seamless.Database.SqlServer.Types.Bit";
            result=$"({result}) switch{{true=>{bit}.One,false=>{bit}.Zero,_=>({bit}?)null}}";
        }
        this.Line($"return {result};");
        return true;
    }
    private void ReturnNext(PlReturnNext next){
        if(this.rowType is null){throw this.Unsupported(next.Start,"RETURN NEXT は、行を返す関数だけに書けます。");}
        PgValue[] values;
        PgBinder? used=null;
        if(next.Value is not{} value){
            // 引数を書かなければ、RETURNS TABLE の列の変数の今の値を返す。
            values=[..this.routine.ResultColumns.Select(column=>this.levels[0].Variables.TryGetValue(column.Name,out var variable)&&variable.Value is{} field?this.Value(variable,field)
                :throw this.Unsupported(next.Start,"RETURN NEXT に、返す値がありません。"))];
        }else if(NamesOf(value.Text) is{} names&&this.Find(names) is{Field:null,Variable:var whole}){
            var content=whole.Row is{} row?new(row,true,false):this.contents.GetValueOrDefault(whole);
            if(content is not{Shape:{} shape,IsMixed:false}){throw this.Unsupported(next.Start,$"変数 {whole.Name} に、どの形の行が入っているか決まりません。");}
            shape.Reads++;
            shape.IsFlagUsed|=!content.IsAssigned;
            values=[..shape.Fields.Select(field=>this.Value(whole,field,content.IsAssigned,shape.Flag))];
        }else{
            var text=this.Text("SELECT ",value);
            used=this.Binder(text);
            values=[this.Bound(used,value,()=>used.Single(text.Query()))];
        }
        if(values.Length!=this.rowTypes.Length){throw this.Unsupported(next.Start,"返す値の数が、関数の列の数と違います。");}
        used??=this.Binder(this.Text("",new("",next.Start)));
        var select=new BoundSelect(new(null),new BoundUnitFrom());
        select.SelectItems.AddRange(values.Select((item,index)=>new BoundSelectItem("",this.ForColumn(used.Cast(item,this.TypeOf(this.rowTypes[index],"戻り値"),-1).Expression,index))));
        this.Line($"{Support}Append({Rows},{Fetched(this.emitter.TableRoutineRows(select,this.rowType,this.rowTypes))});");
    }
    private BoundExpression ForColumn(BoundExpression value,int index){
        var type=SqlServer.SqlServerRoutineCompiler.ExpressionType(this.rowTypes[index],this.catalog.DatabaseCollation);
        return value.Type==type?value:new BoundConvert(value,type,-1);
    }
    private void ReturnQuery(PlReturnQuery query){
        if(this.rowType is null){throw this.Unsupported(query.Start,"RETURN QUERY は、行を返す関数だけに書けます。");}
        var text=this.Text("",query.Query);
        var binder=this.Binder(text);
        var select=this.Bound(binder,query.Query,()=>binder.Rows(text.Query(),[..this.rowTypes.Select(type=>this.TypeOf(type,"戻り値"))]));
        for(var index=0;index<this.rowTypes.Length;index++){select.SelectItems[index]=select.SelectItems[index] with{Expression=this.ForColumn(select.SelectItems[index].Expression,index)};}
        this.Counted($"{Support}Append({Rows},{Fetched(this.emitter.TableRoutineRows(select,this.rowType,this.rowTypes))})");
    }
    private bool Raise(PlRaise raise){
        if(raise.Format is not{} format){
            if(this.handlers==0){throw this.Unsupported(raise.Start,"何も書かない RAISE は、EXCEPTION の処理の中だけに書けます。");}
            this.Line("throw;");
            return true;
        }
        if(raise.Level is "debug" or "log"){throw this.Unsupported(raise.Start,$"RAISE {raise.Level.ToUpperInvariant()} は、利用者に届くかどうかが元の DB の設定で変わるため、変換できません。");}
        var parts=new List<BoundExpression>();
        var literal=new StringBuilder();
        var next=0;
        for(var index=0;index<format.Length;index++){
            if(format[index]!='%'||index+1<format.Length&&format[index+1]=='%'){
                literal.Append(format[index]);
                if(format[index]=='%'){index++;}
                continue;
            }
            if(next==raise.Arguments.Length){throw this.Unsupported(raise.Start,"RAISE の % の数より、値が少なくなっています。");}
            Flush();
            parts.Add(this.Shown(raise.Arguments[next++]));
        }
        if(next!=raise.Arguments.Length){throw this.Unsupported(raise.Start,"RAISE の % の数より、値が多くなっています。");}
        Flush();
        if(parts.Count==0){parts.Add(Text(""));}
        var message=this.Code(parts.Aggregate(static (left,right)=>new BoundConcat(left,right,PgType.Text.Descriptor)),PgType.Text);
        if(raise.Level!="exception"){
            if(!this.isProcedure){throw this.Unsupported(raise.Start,$"関数の中の RAISE {raise.Level.ToUpperInvariant()} は、文を届ける先が無いため、変換できません。");}
            this.Line($"{Window}.Print({message});");
            return false;
        }
        if(this.isProcedure){
            this.Line($"{Window}.Throw(50000,({message})??\"\",1);");
            return false;
        }
        this.Line($"throw {Support}Raise({message});");
        return true;

        static BoundLiteral Text(string value)=>new(CSharpNames.String(value),PgType.Text.Descriptor);
        void Flush(){
            if(literal.Length>0){parts.Add(Text(literal.ToString()));}
            literal.Clear();
        }
    }
    // 画面に出すときの文字。NULL は <NULL>、真偽は t か f になる。
    private BoundExpression Shown(PlPiece piece){
        var text=this.Text("SELECT ",piece);
        var binder=this.Binder(text);
        var value=this.Bound(binder,piece,()=>binder.Single(text.Query()));
        BoundLiteral Text(string code)=>new(CSharpNames.String(code),PgType.Text.Descriptor);
        var shown=value.Type.Name switch{
            "bool"=>new BoundCase([(new BoundIsNull(value.Expression,false),Text("<NULL>")),(new BoundComparison("Equal",value.Expression,new BoundLiteral("(bool?)true",SqlTypeRules.Bit),null),Text("t"))],Text("f"),PgType.Text.Descriptor),
            // character は、後ろの空白も出る。
            "bpchar"=>new BoundConvert(value.Expression,PgType.Text.Descriptor,-1),
            _=>binder.Cast(value,PgType.Text,-1).Expression
        };
        return value.Type.Name=="bool"?shown:new BoundCoalesce([shown,Text("<NULL>")],PgType.Text.Descriptor);
    }
    private void Diagnostics(PlDiagnostics diagnostics,PlStatement? previous){
        if(previous is not(PlSql{Kind:not "call"} or PlPerform or PlReturnQuery)){throw this.Unsupported(diagnostics.Start,"GET DIAGNOSTICS は、行を数える文のすぐ後ろに書いた物だけを変換できます。");}
        foreach(var (target,item) in diagnostics.Items){
            if(item!="row_count"){throw this.Unsupported(diagnostics.Start,$"GET DIAGNOSTICS の {item.ToUpperInvariant()} は、変換できません。");}
            var field=this.Scalar(target,diagnostics.Start);
            var binder=this.Binder(this.Text("",new("",diagnostics.Start)));
            this.Line($"{field.Code}={this.Code(binder.Cast(new(new BoundLiteral($"(long?){CountName}",PgType.Int8.Descriptor),PgType.Int8),field.Type,-1).Expression,field.Type)};");
        }
    }
    private void EndTransaction(PlEndTransaction end){
        if(!this.isProcedure){throw this.Unsupported(end.Start,"関数の中の COMMIT と ROLLBACK は、変換できません。");}
        // 呼び出し元の取引の中では、PostgreSQL もここでエラーになる。
        this.Line($"if({Window}.TransactionCount!=1){{{Window}.Throw(50000,\"invalid transaction termination\",1);}}");
        this.Line($"{Window}.{(end.IsCommit?"Commit":"Rollback")}Transaction();");
        this.Line($"{Window}.BeginTransaction();");
        if(this.usesClock){this.Line(this.ReadClock());}
    }
}
