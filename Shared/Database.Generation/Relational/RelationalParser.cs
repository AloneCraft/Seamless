using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
namespace Shared.Database.Generation;

/// <summary>
/// `.rel` の構文を読む(言語仕様4章)。字句は <see cref="RelationalLexer"/> が作る。
/// 誤りは REL0001 などの診断にし、次の定義(行の先頭から始まる行)まで読み飛ばして続ける(言語仕様8章)。
/// </summary>
internal sealed class RelationalParser{
    private readonly ImmutableArray<RelationalToken>tokens;
    private readonly List<RelationalDiagnostic>diagnostics;
    private int index;
    private int depth;
    private int completionPosition=-1;
    internal static (RelationalFile File,string[] Steps) ParseCompletion(string text,int position,bool query){
        var diagnostics=new List<RelationalDiagnostic>();
        var parser=new RelationalParser(RelationalLexer.Lex(text,diagnostics),diagnostics){completionPosition=position};
        if(!query){return (parser.ParseFile(),parser.completionSteps);}
        try{
            var body=parser.ParseBlockExpression();
            var name=new RelationalName([new RelationalIdentifier("<補完対象>",body.Span)],body.Span);
            return (new([new(name,false,null,false,[],body,body.Span)]),parser.completionSteps);
        }catch(SyntaxError){return (new([]),parser.completionSteps);}
    }
    private string[] completionSteps=[];

    private RelationalParser(ImmutableArray<RelationalToken>tokens,List<RelationalDiagnostic>diagnostics){
        this.tokens=tokens;
        this.diagnostics=diagnostics;
    }

    /// <summary>`.rel` の文字列を読み、構文木と診断(位置の順)を返す。</summary>
    public static RelationalParseResult Parse(string text){
        var diagnostics=new List<RelationalDiagnostic>();
        var tokens=RelationalLexer.Lex(text,diagnostics);
        var parser=new RelationalParser(tokens,diagnostics);
        var file=parser.ParseFile();
        var sorted=diagnostics.OrderBy(diagnostic=>diagnostic.Span.Start).ToImmutableArray();
        return new RelationalParseResult(file,sorted);
    }

    internal static (RelationalPipeline? Body,ImmutableArray<RelationalDiagnostic> Diagnostics) ParseQuery(string text){
        var diagnostics=new List<RelationalDiagnostic>();
        var parser=new RelationalParser(RelationalLexer.Lex(text,diagnostics),diagnostics);
        RelationalPipeline? body=null;
        try{
            body=parser.ParseBlockExpression();
            parser.Expect(RelationalTokenKind.EndOfFile,"クエリは1つの式で書く");
        }catch(SyntaxError error){
            diagnostics.Add(new RelationalDiagnostic(error.Id,error.Message,error.Token.Span));
        }
        return (body,diagnostics.OrderBy(diagnostic=>diagnostic.Span.Start).ToImmutableArray());
    }

    private RelationalToken Current=>this.tokens[this.index];

    private RelationalToken Previous=>this.tokens[Math.Max(0,this.index-1)];

    private RelationalToken PeekToken(int offset)=>this.tokens[Math.Min(this.tokens.Length-1,this.index+offset)];

    private RelationalFile ParseFile(){
        var declarations=ImmutableArray.CreateBuilder<RelationalDeclaration>();
        RelationalName? database=null;
        if(this.IsScope("database")){
            try{
                database=this.ParseScopeName();
                this.ParseDeclarations(declarations,null);
                this.Expect(RelationalTokenKind.Dedent,"`database` の範囲の終わりが要る");
                this.Expect(RelationalTokenKind.EndOfFile,"`database` の外には定義を書けない");
            }catch(SyntaxError error){
                this.diagnostics.Add(new RelationalDiagnostic(error.Id,error.Message,error.Token.Span));
            }
        }else{
            this.ParseDeclarations(declarations,null);
        }
        return new RelationalFile(declarations.ToImmutable()){Database=database};
    }

    private void ParseDeclarations(ImmutableArray<RelationalDeclaration>.Builder declarations,RelationalName? schema){
        var scopeDepth=this.depth;
        while(this.Current.Kind!=RelationalTokenKind.EndOfFile&&
            !(scopeDepth>0&&this.depth==scopeDepth&&this.Current.Kind==RelationalTokenKind.Dedent)){
            var before=this.index;
            try{
                if(this.depth!=scopeDepth||this.Current.Kind==RelationalTokenKind.Indent||this.Current.Kind==RelationalTokenKind.Dedent){
                    throw new SyntaxError(this.Current,"定義は所属する範囲の先頭と同じ深さに書く");
                }
                if(this.IsScope("schema")){
                    if(schema is not null){throw new SyntaxError(this.Current,"`schema` の中に `schema` を書けない。名前は `Sales.Archive` のように書く");}
                    var name=this.ParseScopeName();
                    this.ParseDeclarations(declarations,name);
                    this.Expect(RelationalTokenKind.Dedent,"`schema` の範囲の終わりが要る");
                }else{
                    declarations.Add(this.ParseDeclaration() with{Schema=schema});
                }
            }catch(SyntaxError error){
                this.diagnostics.Add(new RelationalDiagnostic(error.Id,error.Message,error.Token.Span));
                this.Recover(scopeDepth);
            }
            if(this.index==before){
                this.Advance();
            }
        }
    }

    private bool IsScope(string name)=>this.Current.Kind==RelationalTokenKind.Identifier&&this.Current.Text==name&&
        this.Current.Span.Length==name.Length&&this.PeekToken(1).Kind==RelationalTokenKind.Identifier;

    private RelationalName ParseScopeName(){
        var kind=this.Advance().Text;
        var name=this.ParseName("`"+kind+"` の名前が要る");
        this.ExpectNewLine();
        this.Expect(RelationalTokenKind.Indent,"`"+kind+"` の中身を字下げして書く");
        return name;
    }

    /// <summary>次の定義(字下げ0の行の先頭)まで読み飛ばす。</summary>
    private void Recover(int scopeDepth){
        while(this.Current.Kind!=RelationalTokenKind.EndOfFile){
            var atLineStart=this.index==0||this.Previous.Kind==RelationalTokenKind.NewLine||this.Previous.Kind==RelationalTokenKind.Dedent;
            var structural=this.Current.Kind==RelationalTokenKind.NewLine||this.Current.Kind==RelationalTokenKind.Indent||this.Current.Kind==RelationalTokenKind.Dedent;
            if(this.depth==scopeDepth&&(atLineStart&&!structural||scopeDepth>0&&this.Current.Kind==RelationalTokenKind.Dedent)){
                return;
            }
            this.Advance();
        }
    }

    private RelationalDeclaration ParseDeclaration(){
        var start=this.Current;
        var isRecursive=false;
        int? limit=null;
        if(this.Accept(RelationalTokenKind.Rec)){
            isRecursive=true;
            if(this.Accept(RelationalTokenKind.OpenParen)){
                var count=this.Expect(RelationalTokenKind.IntegerLiteral,"`rec(数)` の数は整数で書く");
                if(count.Value is not int value||value<=0){
                    throw new SyntaxError(count,"`rec(数)` の数は1以上の `int` で書く");
                }
                limit=value;
                this.Expect(RelationalTokenKind.CloseParen,"`)` が要る");
            }
        }
        var name=this.ParseName("定義の名前が要る");
        if(!isRecursive&&this.Current.Kind==RelationalTokenKind.Identifier){
            return this.ParseScalarDeclaration(start,name);
        }
        var hasParameterList=false;
        var parameters=ImmutableArray.CreateBuilder<RelationalParameter>();
        if(this.Accept(RelationalTokenKind.OpenParen)){
            hasParameterList=true;
            if(this.Current.Kind!=RelationalTokenKind.CloseParen){
                do{
                    parameters.Add(this.ParseParameter());
                }while(this.Accept(RelationalTokenKind.Comma));
            }
            this.Expect(RelationalTokenKind.CloseParen,"`)` が要る");
        }
        if(this.Current.Kind!=RelationalTokenKind.NewLine){
            this.Expect(RelationalTokenKind.Equals,"宣言の後ろで改行するか、`=` に続けて1行で書く");
            if(hasParameterList&&this.Current.Kind==RelationalTokenKind.NewLine){
                throw new SyntaxError(this.Previous,"関数の本体を字下げするときは `=` を省く");
            }
        }
        RelationalPipeline body;
        if(this.Accept(RelationalTokenKind.NewLine)){
            this.Expect(RelationalTokenKind.Indent,"本体を深く字下げした塊で書く");
            body=this.ParseBlockExpression();
            this.Expect(RelationalTokenKind.Dedent,"塊の終わりが要る");
        }else{
            body=this.ParseLineExpression();
            this.ExpectNewLine();
            if(this.Current.Kind==RelationalTokenKind.Indent){
                throw new SyntaxError(this.Current,"1行で書いた定義の後ろに、字下げした行は続けられない。本体をすべて字下げして書く");
            }
        }
        return new RelationalDeclaration(name,isRecursive,limit,hasParameterList,parameters.ToImmutable(),body,this.SpanFrom(start));
    }

    private RelationalDeclaration ParseScalarDeclaration(RelationalToken start,RelationalName returnType){
        var name=this.ParseName("スカラー演算子の名前が要る");
        this.Expect(RelationalTokenKind.OpenParen,"スカラー演算子の引数は `()` で囲む");
        var parameters=ImmutableArray.CreateBuilder<RelationalParameter>();
        if(this.Current.Kind!=RelationalTokenKind.CloseParen){
            do{
                parameters.Add(this.ParseParameter());
            }while(this.Accept(RelationalTokenKind.Comma));
        }
        this.Expect(RelationalTokenKind.CloseParen,"`)` が要る");
        this.Expect(RelationalTokenKind.Equals,"スカラー演算子の引数の後ろに `=` が要る");
        var expression=this.ParseExpression();
        this.ExpectNewLine();
        var span=this.SpanFrom(start);
        return new RelationalDeclaration(name,false,null,true,parameters.ToImmutable(),
            new RelationalPipeline(new RelationalScalarBody(returnType,expression,span),[],span),span);
    }

    private RelationalParameter ParseParameter(){
        var start=this.Current;
        var type=this.ParseName("引数の型が要る");
        if(this.Current.Kind==RelationalTokenKind.Question){
            this.diagnostics.Add(new RelationalDiagnostic("REL0205","NULL は扱わない。引数の型に `?` は付けられない",this.Current.Span));
            this.Advance();
        }
        var name=this.ExpectIdentifier("引数は `型 名前` と書く");
        return new RelationalParameter(name,type,this.SpanFrom(start));
    }

    private RelationalName ParseName(string message){
        var start=this.Current;
        var parts=ImmutableArray.CreateBuilder<RelationalIdentifier>();
        parts.Add(this.ExpectIdentifier(message));
        while(this.Accept(RelationalTokenKind.Dot)){
            parts.Add(this.ExpectIdentifier("`.` の後ろに名前が要る"));
        }
        return new RelationalName(parts.ToImmutable(),this.SpanFrom(start));
    }

    /// <summary>1行の式。元の関係に `|>` で段をつなぐ。</summary>
    private RelationalPipeline ParseLineExpression(){
        var start=this.Current;
        var source=this.ParseSource();
        var steps=ImmutableArray.CreateBuilder<RelationalStep>();
        while(this.Accept(RelationalTokenKind.Pipe)){
            steps.Add(this.ParseInlineStep());
        }
        return new RelationalPipeline(source,steps.ToImmutable(),this.SpanFrom(start));
    }

    /// <summary>字下げの塊。1行目が元の関係(`|>` でつないでよい)、同じ深さの次の行からが段。</summary>
    private RelationalPipeline ParseBlockExpression(){
        var start=this.Current;
        var first=this.ParseLineExpression();
        this.ExpectNewLine();
        var steps=ImmutableArray.CreateBuilder<RelationalStep>();
        steps.AddRange(first.Steps);
        while(this.Current.Kind!=RelationalTokenKind.Dedent&&this.Current.Kind!=RelationalTokenKind.EndOfFile){
            steps.Add(this.ParseStepLine());
        }
        return new RelationalPipeline(first.Source,steps.ToImmutable(),this.SpanFrom(start));
    }

    private RelationalSource ParseSource(){
        var start=this.Current;
        var source=this.ParseInput();
        if(!this.Accept(RelationalTokenKind.As)){return source;}
        var alias=this.ExpectIdentifier("`as` の後ろに入力の別名が要る");
        return source with{Alias=alias,Span=this.SpanFrom(start)};
    }
    private RelationalSource ParseInput(){
        var start=this.Current;
        if(this.Accept(RelationalTokenKind.OpenParen)){
            var inner=this.ParseLineExpression();
            this.Expect(RelationalTokenKind.CloseParen,"`)` が要る");
            return new RelationalParenthesized(inner,this.SpanFrom(start));
        }
        if(this.Current.Kind!=RelationalTokenKind.Identifier){
            throw new SyntaxError(this.Current,"関係の名前が要る");
        }
        var name=this.ParseName("関係の名前が要る");
        var arguments=ImmutableArray.CreateBuilder<RelationalExpression>();
        var hasArgumentList=false;
        if(this.Accept(RelationalTokenKind.OpenParen)){
            hasArgumentList=true;
            if(this.Current.Kind!=RelationalTokenKind.CloseParen){
                do{
                    arguments.Add(this.ParseExpression());
                }while(this.Accept(RelationalTokenKind.Comma));
            }
            this.Expect(RelationalTokenKind.CloseParen,"`)` が要る");
        }
        return new RelationalReference(name,hasArgumentList,arguments.ToImmutable(),this.SpanFrom(start));
    }

    /// <summary>右側の式を1行で書いた形。元の関係だけで、段は丸括弧の中に書く。</summary>
    private RelationalPipeline ParseSourcePipeline(){
        var start=this.Current;
        var source=this.ParseSource();
        return new RelationalPipeline(source,ImmutableArray<RelationalStep>.Empty,this.SpanFrom(start));
    }

    /// <summary>`|>` の後ろの段。塊を伴う書き方はできない。</summary>
    private RelationalStep ParseInlineStep(){
        if(this.Current.Span.Start==this.completionPosition){return this.ParseCompletionStep(false);}
        var start=this.Current;
        switch(this.Current.Kind){
            case RelationalTokenKind.Where:{
                this.Advance();
                var condition=this.ParseExpression();
                return new RelationalWhere(condition,this.SpanFrom(start));
            }
            case RelationalTokenKind.Project:
            case RelationalTokenKind.Rename:
            case RelationalTokenKind.Extend:
            case RelationalTokenKind.Remove:
                this.Advance();
                return this.ParseListStep(start,false);
            case RelationalTokenKind.Join:{
                this.Advance();
                if(this.Current.Kind==RelationalTokenKind.On){
                    throw new SyntaxError(this.Current,"1行で書く join は `join 関係 on 条件` の順に書く");
                }
                var right=this.ParseSourcePipeline();
                RelationalExpression? condition=null;
                if(this.Accept(RelationalTokenKind.On)){
                    condition=this.ParseExpression();
                }
                return new RelationalJoin(right,condition,this.SpanFrom(start)){OperatorSpan=start.Span};
            }
            case RelationalTokenKind.Matching:
            case RelationalTokenKind.Not:
            case RelationalTokenKind.Union:
            case RelationalTokenKind.Intersect:
            case RelationalTokenKind.Except:
            case RelationalTokenKind.Divide:{
                var keyword=this.ParseBinaryStepKeyword();
                var right=this.ParseSourcePipeline();
                return this.BinaryStep(keyword,right,start);
            }
            case RelationalTokenKind.Group:
                throw new SyntaxError(this.Current,"`group` は集約を字下げの塊で書く(1行の書き方は無い)");
            default:
                throw new SyntaxError(this.Current,"段(where・project・join など)が要る");
        }
    }

    /// <summary>字下げで並べた段の行1つ。塊を伴ってよい。</summary>
    private RelationalStep ParseStepLine(){
        if(this.Current.Span.Start==this.completionPosition){return this.ParseCompletionStep(true);}
        var start=this.Current;
        switch(this.Current.Kind){
            case RelationalTokenKind.Where:{
                this.Advance();
                var condition=this.ParseExpression();
                this.ExpectStepLineEnd();
                return new RelationalWhere(condition,this.SpanFrom(start));
            }
            case RelationalTokenKind.Project:
            case RelationalTokenKind.Rename:
            case RelationalTokenKind.Extend:
            case RelationalTokenKind.Remove:{
                this.Advance();
                if(this.AcceptBlockStart()){
                    var step=this.ParseListStep(start,true);
                    this.Expect(RelationalTokenKind.Dedent,"塊の終わりが要る");
                    return step;
                }
                var inline=this.ParseListStep(start,false);
                this.ExpectStepLineEnd();
                return inline;
            }
            case RelationalTokenKind.Join:{
                this.Advance();
                if(this.Accept(RelationalTokenKind.On)){
                    var condition=this.ParseExpression();
                    if(!this.AcceptBlockStart()){
                        throw new SyntaxError(this.Current,"`join on 条件` の下に、右側の式を字下げした塊で書く(1行なら `join 関係 on 条件`)");
                    }
                    var right=this.ParseBlockExpression();
                    this.Expect(RelationalTokenKind.Dedent,"塊の終わりが要る");
                    return new RelationalJoin(right,condition,this.SpanFrom(start)){OperatorSpan=start.Span};
                }
                if(this.AcceptBlockStart()){
                    var right=this.ParseBlockExpression();
                    this.Expect(RelationalTokenKind.Dedent,"塊の終わりが要る");
                    return new RelationalJoin(right,null,this.SpanFrom(start)){OperatorSpan=start.Span};
                }
                var inlineRight=this.ParseSourcePipeline();
                RelationalExpression? inlineCondition=null;
                if(this.Accept(RelationalTokenKind.On)){
                    inlineCondition=this.ParseExpression();
                }
                this.ExpectStepLineEnd();
                return new RelationalJoin(inlineRight,inlineCondition,this.SpanFrom(start)){OperatorSpan=start.Span};
            }
            case RelationalTokenKind.Matching:
            case RelationalTokenKind.Not:
            case RelationalTokenKind.Union:
            case RelationalTokenKind.Intersect:
            case RelationalTokenKind.Except:
            case RelationalTokenKind.Divide:{
                var keyword=this.ParseBinaryStepKeyword();
                if(this.AcceptBlockStart()){
                    var right=this.ParseBlockExpression();
                    this.Expect(RelationalTokenKind.Dedent,"塊の終わりが要る");
                    return this.BinaryStep(keyword,right,start);
                }
                var inlineRight=this.ParseSourcePipeline();
                this.ExpectStepLineEnd();
                return this.BinaryStep(keyword,inlineRight,start);
            }
            case RelationalTokenKind.Group:
                return this.ParseGroup();
            case RelationalTokenKind.Indent:
                throw new SyntaxError(this.Current,"ここで字下げを深くできない(同じ塊の中では同じ深さにそろえる)");
            case RelationalTokenKind.Pipe:
                throw new SyntaxError(this.Current,"字下げで並べた段の行は `|>` で始めない。段の語(where・project・join など)から書く");
            default:
                throw new SyntaxError(this.Current,"段(where・project・join など)が要る");
        }
    }

    /// <summary>二項演算子を読み、診断に使う演算子全体の範囲を取得する。</summary>
    private (RelationalTokenKind Kind,RelationalSpan Span) ParseBinaryStepKeyword(){
        var keyword=this.Advance();
        if(keyword.Kind==RelationalTokenKind.Not){
            this.Expect(RelationalTokenKind.Matching,"`not` の後ろには `matching` を書く");
        }
        return (keyword.Kind,this.SpanFrom(keyword));
    }

    private RelationalStep BinaryStep((RelationalTokenKind Kind,RelationalSpan Span) keyword,RelationalPipeline right,RelationalToken start){
        var span=this.SpanFrom(start);
        switch(keyword.Kind){
            case RelationalTokenKind.Matching:
                return new RelationalMatching(right,false,span){OperatorSpan=keyword.Span};
            case RelationalTokenKind.Not:
                return new RelationalMatching(right,true,span){OperatorSpan=keyword.Span};
            case RelationalTokenKind.Union:
                return new RelationalSetOperation(RelationalSetOperator.Union,right,span);
            case RelationalTokenKind.Intersect:
                return new RelationalSetOperation(RelationalSetOperator.Intersect,right,span);
            case RelationalTokenKind.Except:
                return new RelationalSetOperation(RelationalSetOperator.Except,right,span);
            default:
                return new RelationalDivide(right,span);
        }
    }

    /// <summary>
    /// `project`・`rename`・`extend`・`remove` の並び。語は <paramref name="start"/> で読み終えている。
    /// <paramref name="block"/> なら1行に1項目ずつ(各行の後ろの改行も読む)、そうでなければ1行にカンマで区切る。
    /// </summary>
    private RelationalStep ParseListStep(RelationalToken start,bool block){
        switch(start.Kind){
            case RelationalTokenKind.Project:
                return new RelationalProject(this.ParseList(this.ParseProjectItem,block),this.SpanFrom(start));
            case RelationalTokenKind.Rename:
                return new RelationalRename(this.ParseList(this.ParseRenameItem,block),this.SpanFrom(start));
            case RelationalTokenKind.Extend:
                return new RelationalExtend(this.ParseList(this.ParseAssignment,block),this.SpanFrom(start));
            default:
                return new RelationalRemove(this.ParseList(()=>this.ExpectIdentifier("除く列の名前が要る"),block),this.SpanFrom(start));
        }
    }

    private ImmutableArray<T>ParseList<T>(Func<T>parseItem,bool block){
        var items=ImmutableArray.CreateBuilder<T>();
        if(block){
            do{
                items.Add(parseItem());
                if(this.Current.Kind==RelationalTokenKind.Comma){
                    throw new SyntaxError(this.Current,"字下げした並びは1行に1項目ずつ書く(カンマで区切るなら1行に書く)");
                }
                this.ExpectNewLine();
            }while(this.Current.Kind!=RelationalTokenKind.Dedent&&this.Current.Kind!=RelationalTokenKind.EndOfFile);
            return items.ToImmutable();
        }
        do{
            items.Add(parseItem());
        }while(this.Accept(RelationalTokenKind.Comma));
        return items.ToImmutable();
    }

    private RelationalProjectItem ParseProjectItem(){
        var start=this.Current;
        var name=this.ExpectIdentifier("列の名前が要る");
        RelationalExpression? expression=null;
        if(this.Accept(RelationalTokenKind.Equals)){
            expression=this.ParseExpression();
        }
        return new RelationalProjectItem(name,expression,this.SpanFrom(start));
    }

    private RelationalRenameItem ParseRenameItem(){
        var start=this.Current;
        var from=this.ExpectIdentifier("変える前の列の名前が要る");
        if(from.Span.Start==this.completionPosition&&this.Current.Kind!=RelationalTokenKind.Arrow){return new(from,from,from.Span);}
        this.Expect(RelationalTokenKind.Arrow,"改名は `旧名 -> 新名` と書く");
        var to=this.ExpectIdentifier("新しい列の名前が要る");
        return new RelationalRenameItem(from,to,this.SpanFrom(start));
    }

    private RelationalAssignment ParseAssignment(){
        var start=this.Current;
        var name=this.ExpectIdentifier("足す列の名前が要る");
        this.Expect(RelationalTokenKind.Equals,"`extend` は `新しい列 = 式` と書く");
        var expression=this.ParseExpression();
        return new RelationalAssignment(name,expression,this.SpanFrom(start));
    }

    private RelationalGroup ParseGroup(){
        var start=this.Advance();
        var keys=ImmutableArray.CreateBuilder<RelationalIdentifier>();
        if(this.Current.Kind!=RelationalTokenKind.NewLine){
            do{
                keys.Add(this.ExpectIdentifier("グループのキーの列の名前が要る"));
            }while(this.Accept(RelationalTokenKind.Comma));
        }
        if(!this.AcceptBlockStart()){
            if(keys.Any(key=>key.Span.Start==this.completionPosition)){return new(keys.ToImmutable(),[],this.SpanFrom(start));}
            if(this.Current.Kind==RelationalTokenKind.NewLine){
                throw new SyntaxError(this.PeekToken(1),"`group` の下に、集約を字下げした塊で書く");
            }
            throw new SyntaxError(this.Current,"`group` の後ろはキーの列の名前だけを書き、集約は次の行から字下げして書く");
        }
        var aggregates=ImmutableArray.CreateBuilder<RelationalAggregate>();
        do{
            aggregates.Add(this.ParseAggregate());
        }while(this.Current.Kind!=RelationalTokenKind.Dedent&&this.Current.Kind!=RelationalTokenKind.EndOfFile);
        this.Expect(RelationalTokenKind.Dedent,"塊の終わりが要る");
        return new RelationalGroup(keys.ToImmutable(),aggregates.ToImmutable(),this.SpanFrom(start));
    }

    private RelationalAggregate ParseAggregate(){
        var start=this.Current;
        var name=this.ExpectIdentifier("集約の結果の列の名前が要る");
        this.Expect(RelationalTokenKind.Equals,"集約は `名前 = 集約(式)` と書く");
        var functionToken=this.Current;
        var functionName=this.ExpectIdentifier("集約(count・sum・min・max・avg)が要る");
        RelationalAggregateFunction function;
        if(functionName.Span.Start==this.completionPosition){
            this.completionSteps=["count","sum","min","max","avg"];
            function=RelationalAggregateFunction.Count;
            if(this.Current.Kind==RelationalTokenKind.NewLine){
                this.Advance();
                return new(name,function,null,this.SpanFrom(start));
            }
        }else switch(functionName.Name){
            case "count":
                function=RelationalAggregateFunction.Count;
                break;
            case "sum":
                function=RelationalAggregateFunction.Sum;
                break;
            case "min":
                function=RelationalAggregateFunction.Min;
                break;
            case "max":
                function=RelationalAggregateFunction.Max;
                break;
            case "avg":
                function=RelationalAggregateFunction.Avg;
                break;
            default:
                throw new SyntaxError(functionToken,"集約は count・sum・min・max・avg のどれか");
        }
        this.Expect(RelationalTokenKind.OpenParen,"集約の後ろに `(` が要る");
        RelationalExpression? argument=null;
        if(function==RelationalAggregateFunction.Count){
            if(this.Current.Kind!=RelationalTokenKind.CloseParen){
                throw new SyntaxError(this.Current,"`count()` は引数を書かない");
            }
        }else{
            argument=this.ParseExpression();
        }
        this.Expect(RelationalTokenKind.CloseParen,"`)` が要る");
        this.ExpectNewLine();
        return new RelationalAggregate(name,function,argument,this.SpanFrom(start));
    }
    private RelationalStep ParseCompletionStep(bool block){
        var marker=this.Advance();
        this.completionSteps=["where","project","rename","extend","remove","join","matching","not matching","union","intersect","except","divide"];
        if(block){
            this.completionSteps=[..this.completionSteps,"group"];
            this.ExpectStepLineEnd();
        }
        return new RelationalWhere(new RelationalColumnReference(marker.Text,marker.Span),marker.Span);
    }

    private RelationalExpression ParseExpression()=>this.ParseOr();

    private RelationalExpression ParseOr(){
        var left=this.ParseAnd();
        while(this.Current.Kind==RelationalTokenKind.OrOr){
            this.Advance();
            var right=this.ParseAnd();
            left=new RelationalBinary(RelationalBinaryOperator.Or,left,right,left.Span.To(right.Span));
        }
        return left;
    }

    private RelationalExpression ParseAnd(){
        var left=this.ParseEquality();
        while(this.Current.Kind==RelationalTokenKind.AndAnd){
            this.Advance();
            var right=this.ParseEquality();
            left=new RelationalBinary(RelationalBinaryOperator.And,left,right,left.Span.To(right.Span));
        }
        return left;
    }

    private RelationalExpression ParseEquality(){
        var left=this.ParseComparison();
        if(!TryGetEqualityOperator(this.Current.Kind,out var op)){
            return left;
        }
        this.Advance();
        var right=this.ParseComparison();
        if(TryGetEqualityOperator(this.Current.Kind,out _)){
            throw new SyntaxError(this.Current,"`==`・`!=` は続けて書けない。丸括弧か `&&` で分ける");
        }
        return new RelationalBinary(op,left,right,left.Span.To(right.Span));
    }

    private RelationalExpression ParseComparison(){
        var left=this.ParseAdditive();
        if(!TryGetComparisonOperator(this.Current.Kind,out var op)){
            return left;
        }
        this.Advance();
        var right=this.ParseAdditive();
        if(TryGetComparisonOperator(this.Current.Kind,out _)){
            throw new SyntaxError(this.Current,"`<`・`<=`・`>`・`>=` は続けて書けない。`&&` で分ける");
        }
        return new RelationalBinary(op,left,right,left.Span.To(right.Span));
    }

    private RelationalExpression ParseAdditive(){
        var left=this.ParseMultiplicative();
        while(true){
            RelationalBinaryOperator op;
            if(this.Current.Kind==RelationalTokenKind.Plus){
                op=RelationalBinaryOperator.Add;
            }else if(this.Current.Kind==RelationalTokenKind.Minus){
                op=RelationalBinaryOperator.Subtract;
            }else{
                return left;
            }
            this.Advance();
            var right=this.ParseMultiplicative();
            left=new RelationalBinary(op,left,right,left.Span.To(right.Span));
        }
    }

    private RelationalExpression ParseMultiplicative(){
        var left=this.ParseUnary();
        while(true){
            RelationalBinaryOperator op;
            if(this.Current.Kind==RelationalTokenKind.Star){
                op=RelationalBinaryOperator.Multiply;
            }else if(this.Current.Kind==RelationalTokenKind.Slash){
                op=RelationalBinaryOperator.Divide;
            }else if(this.Current.Kind==RelationalTokenKind.Percent){
                op=RelationalBinaryOperator.Remainder;
            }else{
                return left;
            }
            this.Advance();
            var right=this.ParseUnary();
            left=new RelationalBinary(op,left,right,left.Span.To(right.Span));
        }
    }

    private RelationalExpression ParseUnary(){
        var start=this.Current;
        if(this.Accept(RelationalTokenKind.Bang)){
            var operand=this.ParseUnary();
            return new RelationalUnary(RelationalUnaryOperator.Not,operand,start.Span.To(operand.Span));
        }
        if(this.Accept(RelationalTokenKind.Minus)){
            var operand=this.ParseUnary();
            return new RelationalUnary(RelationalUnaryOperator.Negate,operand,start.Span.To(operand.Span));
        }
        return this.ParsePrimary();
    }

    private RelationalExpression ParsePrimary(){
        var token=this.Current;
        switch(token.Kind){
            case RelationalTokenKind.IntegerLiteral:
            case RelationalTokenKind.LongLiteral:
            case RelationalTokenKind.DecimalLiteral:
            case RelationalTokenKind.DoubleLiteral:
            case RelationalTokenKind.StringLiteral:
                this.Advance();
                return new RelationalLiteral(token.Kind,token.Value,token.Span);
            case RelationalTokenKind.True:
                this.Advance();
                return new RelationalLiteral(token.Kind,true,token.Span);
            case RelationalTokenKind.False:
                this.Advance();
                return new RelationalLiteral(token.Kind,false,token.Span);
            case RelationalTokenKind.Null:
                this.Advance();
                this.diagnostics.Add(new RelationalDiagnostic("REL0205","NULL は扱わない。`null` は書けない",token.Span));
                return new RelationalLiteral(token.Kind,null,token.Span);
            case RelationalTokenKind.Identifier:{
                var name=this.ParseName("列・引数・スカラー演算子の名前が要る");
                if(this.Accept(RelationalTokenKind.OpenParen)){
                    var arguments=ImmutableArray.CreateBuilder<RelationalExpression>();
                    if(this.Current.Kind!=RelationalTokenKind.CloseParen){
                        do{
                            arguments.Add(this.ParseExpression());
                        }while(this.Accept(RelationalTokenKind.Comma));
                    }
                    this.Expect(RelationalTokenKind.CloseParen,"`)` が要る");
                    return new RelationalScalarCall(name,arguments.ToImmutable(),this.SpanFrom(token));
                }
                if(name.Parts.Length==2){
                    return new RelationalColumnReference(name.Parts[1].Name,name.Span){Qualifier=name.Parts[0],NameSpan=name.Parts[1].Span};
                }
                if(name.Parts.Length!=1){throw new SyntaxError(token,"列の参照は `入力名.列名` と書く");}
                return new RelationalColumnReference(token.Text,token.Span);
            }
            case RelationalTokenKind.Parameter:
                this.Advance();
                return new RelationalParameterReference(token.Text,token.Span);
            case RelationalTokenKind.OpenParen:{
                this.Advance();
                var inner=this.ParseExpression();
                this.Expect(RelationalTokenKind.CloseParen,"`)` が要る");
                return inner;
            }
            default:
                throw new SyntaxError(token,"式が要る");
        }
    }

    private static bool TryGetEqualityOperator(RelationalTokenKind kind,out RelationalBinaryOperator op){
        switch(kind){
            case RelationalTokenKind.EqualsEquals:
                op=RelationalBinaryOperator.Equal;
                return true;
            case RelationalTokenKind.NotEquals:
                op=RelationalBinaryOperator.NotEqual;
                return true;
            default:
                op=default;
                return false;
        }
    }

    private static bool TryGetComparisonOperator(RelationalTokenKind kind,out RelationalBinaryOperator op){
        switch(kind){
            case RelationalTokenKind.Less:
                op=RelationalBinaryOperator.Less;
                return true;
            case RelationalTokenKind.LessEquals:
                op=RelationalBinaryOperator.LessOrEqual;
                return true;
            case RelationalTokenKind.Greater:
                op=RelationalBinaryOperator.Greater;
                return true;
            case RelationalTokenKind.GreaterEquals:
                op=RelationalBinaryOperator.GreaterOrEqual;
                return true;
            default:
                op=default;
                return false;
        }
    }

    /// <summary>今が「改行して1段深い字下げ」なら、その2つを読んで真を返す。</summary>
    private bool AcceptBlockStart(){
        if(this.Current.Kind==RelationalTokenKind.NewLine&&this.PeekToken(1).Kind==RelationalTokenKind.Indent){
            this.Advance();
            this.Advance();
            return true;
        }
        return false;
    }

    /// <summary>段の行の終わり。段の行に `|>` で次の段はつなげない(言語仕様4.2の stepLine)。</summary>
    private void ExpectStepLineEnd(){
        if(this.Current.Kind==RelationalTokenKind.Pipe){
            throw new SyntaxError(this.Current,"字下げで並べた段の行は1行に1つの段だけを書く。`|>` でつながず、次の段は次の行に書く");
        }
        this.ExpectNewLine();
    }

    private void ExpectNewLine(){
        if(this.Accept(RelationalTokenKind.NewLine)){
            return;
        }
        if(this.Current.Kind==RelationalTokenKind.Equals){
            throw new SyntaxError(this.Current,"ここに `=` は書けない。等しいかを比べるときは `==` と書く");
        }
        throw new SyntaxError(this.Current,this.Current.Display()+" はここに書けない。行の終わりが要る");
    }

    private RelationalToken Expect(RelationalTokenKind kind,string message){
        if(this.Current.Kind!=kind){
            throw new SyntaxError(this.Current,message);
        }
        return this.Advance();
    }

    private RelationalIdentifier ExpectIdentifier(string message){
        var token=this.Current;
        if(token.Kind!=RelationalTokenKind.Identifier){
            if(IsKeyword(token.Kind)){
                throw new SyntaxError(token,message+"。予約語 `"+token.Text+"` を名前に使うときはバッククォートで囲む");
            }
            throw new SyntaxError(token,message);
        }
        this.Advance();
        return new RelationalIdentifier(token.Text,token.Span);
    }

    private static bool IsKeyword(RelationalTokenKind kind)=>kind>=RelationalTokenKind.Rec&&kind<=RelationalTokenKind.Null;

    private bool Accept(RelationalTokenKind kind){
        if(this.Current.Kind==kind){
            this.Advance();
            return true;
        }
        return false;
    }

    private RelationalToken Advance(){
        var token=this.Current;
        if(token.Kind==RelationalTokenKind.EndOfFile){
            return token;
        }
        if(token.Kind==RelationalTokenKind.Indent){
            this.depth++;
        }else if(token.Kind==RelationalTokenKind.Dedent){
            this.depth--;
        }
        this.index++;
        return token;
    }

    /// <summary><paramref name="start"/> から直前に読んだ字句までの範囲。改行・字下げの印は含めない。</summary>
    private RelationalSpan SpanFrom(RelationalToken start){
        var last=start.Span;
        for(var i=this.index-1;i>=0;i--){
            var token=this.tokens[i];
            if(token.Kind!=RelationalTokenKind.NewLine&&token.Kind!=RelationalTokenKind.Indent&&token.Kind!=RelationalTokenKind.Dedent){
                if(token.Span.End>=start.Span.Start){
                    last=token.Span;
                }
                break;
            }
        }
        return start.Span.To(last);
    }

    private sealed class SyntaxError:Exception{
        public SyntaxError(RelationalToken token,string message,string id="REL0001"):base(message){
            this.Token=token;
            this.Id=id;
        }

        public RelationalToken Token{get;}

        public string Id{get;}
    }
}
