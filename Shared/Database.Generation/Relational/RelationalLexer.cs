using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
namespace Shared.Database.Generation;

/// <summary>
/// `.rel` の文字列を字句に分ける(言語仕様3章・4.1)。
/// 字下げから <see cref="RelationalTokenKind.NewLine"/>・<see cref="RelationalTokenKind.Indent"/>・<see cref="RelationalTokenKind.Dedent"/> を作る(Python と同じやり方)。
/// 空行とコメントだけの行は字下げの判断に使わない。丸括弧は1行の中で閉じる。
/// </summary>
internal sealed class RelationalLexer{
    private readonly string text;
    private readonly List<RelationalDiagnostic>diagnostics;
    private int position;
    private int line=1;
    private int lineStart;
    private int parenDepth;
    private RelationalSpan openParen;
    private bool tokenOnPhysicalLine;

    private RelationalLexer(string text,List<RelationalDiagnostic>diagnostics){
        this.text=text;
        this.diagnostics=diagnostics;
    }

    /// <summary>字句に分ける。誤りは <paramref name="diagnostics"/> に足し、読み続ける。最後は必ず <see cref="RelationalTokenKind.EndOfFile"/>。</summary>
    public static ImmutableArray<RelationalToken>Lex(string text,List<RelationalDiagnostic>diagnostics){
        var lexer=new RelationalLexer(text,diagnostics);
        var lines=lexer.ScanLines();
        return lexer.Layout(lines);
    }

    private List<List<RelationalToken>>ScanLines(){
        var lines=new List<List<RelationalToken>>();
        var current=new List<RelationalToken>();
        if(this.text.Length>0&&this.text[0]=='﻿'){
            this.position=1;
            this.lineStart=1;
        }
        while(this.position<this.text.Length){
            var c=this.text[this.position];
            if(c==' '){
                this.position++;
                continue;
            }
            if(c=='\t'){
                if(!this.tokenOnPhysicalLine){
                    this.Report(this.position,1,"字下げにタブは使えない。空白で字下げする");
                }
                this.position++;
                continue;
            }
            if(c=='\r'||c=='\n'){
                this.EndLine(lines,ref current);
                this.NextPhysicalLine();
                continue;
            }
            if(c=='/'&&this.Peek(1)=='/'){
                while(this.position<this.text.Length&&this.text[this.position]!='\r'&&this.text[this.position]!='\n'){
                    this.position++;
                }
                continue;
            }
            if(c=='/'&&this.Peek(1)=='*'){
                this.SkipBlockComment();
                continue;
            }
            var token=this.ScanToken();
            this.tokenOnPhysicalLine=true;
            if(token is not null){
                current.Add(token);
            }
        }
        this.EndLine(lines,ref current);
        return lines;
    }

    private void EndLine(List<List<RelationalToken>>lines,ref List<RelationalToken>current){
        if(this.parenDepth>0){
            this.diagnostics.Add(new RelationalDiagnostic("REL0001","丸括弧が閉じていない。丸括弧は1行の中で閉じる",this.openParen));
            this.parenDepth=0;
        }
        if(current.Count>0){
            lines.Add(current);
            current=new List<RelationalToken>();
        }
    }

    private void NextPhysicalLine(){
        if(this.text[this.position]=='\r'&&this.Peek(1)=='\n'){
            this.position+=2;
        }else{
            this.position++;
        }
        this.line++;
        this.lineStart=this.position;
        this.tokenOnPhysicalLine=false;
    }

    private void SkipBlockComment(){
        var start=this.position;
        var startLine=this.line;
        var startColumn=start-this.lineStart+1;
        this.position+=2;
        while(this.position<this.text.Length){
            var c=this.text[this.position];
            if(c=='*'&&this.Peek(1)=='/'){
                this.position+=2;
                return;
            }
            if(c=='\r'||c=='\n'){
                var physicalToken=this.tokenOnPhysicalLine;
                this.NextPhysicalLine();
                // コメントの中の改行は行を分けない。コメントの後ろに続く字句は、コメントの前と同じ行として扱う。
                this.tokenOnPhysicalLine=physicalToken;
                continue;
            }
            this.position++;
        }
        this.diagnostics.Add(new RelationalDiagnostic("REL0001","コメント `/*` が閉じていない",new RelationalSpan(start,start+2,startLine,startColumn)));
    }

    private RelationalToken? ScanToken(){
        var start=this.position;
        var c=this.text[start];
        if(this.IsIdentifierStart(start)){
            var name=this.ScanIdentifierText();
            if(RelationalToken.TryGetKeyword(name,out var keyword)){
                return this.Token(keyword,name,null,start);
            }
            return this.Token(RelationalTokenKind.Identifier,name,null,start);
        }
        if(c=='`'){
            return this.ScanQuotedIdentifier();
        }
        if(c=='@'){
            this.position++;
            if(this.position<this.text.Length&&this.IsIdentifierStart(this.position)){
                var name=this.ScanIdentifierText();
                return this.Token(RelationalTokenKind.Parameter,name,null,start);
            }
            this.Report(start,1,"`@` の後ろには引数の名前を書く");
            return null;
        }
        if(c>='0'&&c<='9'){
            return this.ScanNumber();
        }
        if(c=='"'){
            return this.ScanString();
        }
        this.position++;
        switch(c){
            case '|':
                if(this.Accept('>')){
                    return this.Token(RelationalTokenKind.Pipe,"|>",null,start);
                }
                if(this.Accept('|')){
                    return this.Token(RelationalTokenKind.OrOr,"||",null,start);
                }
                this.Report(start,1,"`|` だけでは使えない。段をつなぐのは `|>`、「または」は `||`");
                return null;
            case '&':
                if(this.Accept('&')){
                    return this.Token(RelationalTokenKind.AndAnd,"&&",null,start);
                }
                this.Report(start,1,"`&` だけでは使えない。「かつ」は `&&`");
                return null;
            case '-':
                if(this.Accept('>')){
                    return this.Token(RelationalTokenKind.Arrow,"->",null,start);
                }
                return this.Token(RelationalTokenKind.Minus,"-",null,start);
            case '=':
                if(this.Accept('=')){
                    return this.Token(RelationalTokenKind.EqualsEquals,"==",null,start);
                }
                return this.Token(RelationalTokenKind.Equals,"=",null,start);
            case '!':
                if(this.Accept('=')){
                    return this.Token(RelationalTokenKind.NotEquals,"!=",null,start);
                }
                return this.Token(RelationalTokenKind.Bang,"!",null,start);
            case '<':
                if(this.Accept('=')){
                    return this.Token(RelationalTokenKind.LessEquals,"<=",null,start);
                }
                return this.Token(RelationalTokenKind.Less,"<",null,start);
            case '>':
                if(this.Accept('=')){
                    return this.Token(RelationalTokenKind.GreaterEquals,">=",null,start);
                }
                return this.Token(RelationalTokenKind.Greater,">",null,start);
            case '+':
                return this.Token(RelationalTokenKind.Plus,"+",null,start);
            case '*':
                return this.Token(RelationalTokenKind.Star,"*",null,start);
            case '/':
                return this.Token(RelationalTokenKind.Slash,"/",null,start);
            case '%':
                return this.Token(RelationalTokenKind.Percent,"%",null,start);
            case '(':
                if(this.parenDepth==0){
                    this.openParen=this.SpanOf(start,1);
                }
                this.parenDepth++;
                return this.Token(RelationalTokenKind.OpenParen,"(",null,start);
            case ')':
                if(this.parenDepth>0){
                    this.parenDepth--;
                }
                return this.Token(RelationalTokenKind.CloseParen,")",null,start);
            case ',':
                return this.Token(RelationalTokenKind.Comma,",",null,start);
            case '.':
                return this.Token(RelationalTokenKind.Dot,".",null,start);
            case ':':
                return this.Token(RelationalTokenKind.Colon,":",null,start);
            case '?':
                return this.Token(RelationalTokenKind.Question,"?",null,start);
            default:
                var length=this.CharLength(start);
                this.Report(start,length,"使えない文字 `"+this.text.Substring(start,length)+"`");
                this.position=start+length;
                return null;
        }
    }

    private RelationalToken? ScanQuotedIdentifier(){
        var start=this.position;
        this.position++;
        var nameStart=this.position;
        while(this.position<this.text.Length&&this.text[this.position]!='`'&&this.text[this.position]!='\r'&&this.text[this.position]!='\n'){
            this.position++;
        }
        if(this.position>=this.text.Length||this.text[this.position]!='`'){
            this.Report(start,this.position-start,"バッククォートが閉じていない");
            return null;
        }
        var name=this.text.Substring(nameStart,this.position-nameStart);
        this.position++;
        if(name.Length==0){
            this.Report(start,2,"バッククォートの中に名前が無い");
            return null;
        }
        return this.Token(RelationalTokenKind.Identifier,name,null,start);
    }

    private RelationalToken? ScanNumber(){
        var start=this.position;
        while(this.position<this.text.Length&&this.text[this.position]>='0'&&this.text[this.position]<='9'){
            this.position++;
        }
        var fraction=false;
        if(this.Peek(0)=='.'&&this.Peek(1)>='0'&&this.Peek(1)<='9'){
            fraction=true;
            this.position++;
            while(this.position<this.text.Length&&this.text[this.position]>='0'&&this.text[this.position]<='9'){
                this.position++;
            }
        }
        var digits=this.text.Substring(start,this.position-start);
        var kind=RelationalTokenKind.IntegerLiteral;
        var suffix=this.Peek(0);
        if(suffix=='m'||suffix=='M'){
            kind=RelationalTokenKind.DecimalLiteral;
            this.position++;
        }else if(!fraction&&(suffix=='L'||suffix=='l')){
            kind=RelationalTokenKind.LongLiteral;
            this.position++;
        }else if(fraction){
            kind=RelationalTokenKind.DoubleLiteral;
        }
        if(this.position<this.text.Length&&this.IsIdentifierPart(this.position)){
            while(this.position<this.text.Length&&this.IsIdentifierPart(this.position)){
                this.position++;
            }
            this.Report(start,this.position-start,"数の書き方が正しくない `"+this.text.Substring(start,this.position-start)+"`");
            return null;
        }
        object value;
        switch(kind){
            case RelationalTokenKind.IntegerLiteral:
                if(int.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var intValue)){
                    value=intValue;
                }else if(long.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var widened)){
                    kind=RelationalTokenKind.LongLiteral;
                    value=widened;
                }else{
                    this.Report(start,this.position-start,"整数が大きすぎる(`long` に収まらない)");
                    return null;
                }
                break;
            case RelationalTokenKind.LongLiteral:
                if(!long.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out var longValue)){
                    this.Report(start,this.position-start,"整数が大きすぎる(`long` に収まらない)");
                    return null;
                }
                value=longValue;
                break;
            case RelationalTokenKind.DecimalLiteral:
                if(!decimal.TryParse(digits,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var decimalValue)){
                    this.Report(start,this.position-start,"`decimal` に収まらない");
                    return null;
                }
                value=decimalValue;
                break;
            default:
                value=double.Parse(digits,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture);
                break;
        }
        return this.Token(kind,digits,value,start);
    }

    private RelationalToken? ScanString(){
        var start=this.position;
        this.position++;
        var builder=new StringBuilder();
        var valid=true;
        while(true){
            if(this.position>=this.text.Length||this.text[this.position]=='\r'||this.text[this.position]=='\n'){
                this.Report(start,this.position-start,"文字列が閉じていない");
                return null;
            }
            var c=this.text[this.position];
            if(c=='"'){
                this.position++;
                break;
            }
            if(c=='\\'){
                var escape=this.Peek(1);
                switch(escape){
                    case '"':
                        builder.Append('"');
                        break;
                    case '\\':
                        builder.Append('\\');
                        break;
                    case 'n':
                        builder.Append('\n');
                        break;
                    case 't':
                        builder.Append('\t');
                        break;
                    default:
                        if(escape=='\0'||escape=='\r'||escape=='\n'){
                            this.position++;
                            continue;
                        }
                        this.Report(this.position,2,"使えないエスケープ `\\"+escape+"`。使えるのは `\\\"` `\\\\` `\\n` `\\t`");
                        valid=false;
                        break;
                }
                this.position+=2;
                continue;
            }
            builder.Append(c);
            this.position++;
        }
        if(!valid){
            return null;
        }
        var value=builder.ToString();
        return this.Token(RelationalTokenKind.StringLiteral,value,value,start);
    }

    private string ScanIdentifierText(){
        var start=this.position;
        this.position+=this.CharLength(this.position);
        while(this.position<this.text.Length&&this.IsIdentifierPart(this.position)){
            this.position+=this.CharLength(this.position);
        }
        return this.text.Substring(start,this.position-start);
    }

    /// <summary>字句を字下げの決まり(言語仕様4.1)で並べ、NewLine・Indent・Dedent を入れる。</summary>
    private ImmutableArray<RelationalToken>Layout(List<List<RelationalToken>>lines){
        var tokens=ImmutableArray.CreateBuilder<RelationalToken>();
        var levels=new List<int>{0};
        foreach(var lineTokens in lines){
            var first=lineTokens[0];
            var indent=first.Span.Column-1;
            var marker=new RelationalSpan(first.Span.Start,first.Span.Start,first.Span.Line,first.Span.Column);
            if(indent>levels[levels.Count-1]){
                levels.Add(indent);
                tokens.Add(new RelationalToken(RelationalTokenKind.Indent,"",null,marker));
            }else{
                while(indent<levels[levels.Count-1]){
                    levels.RemoveAt(levels.Count-1);
                    tokens.Add(new RelationalToken(RelationalTokenKind.Dedent,"",null,marker));
                }
                if(indent!=levels[levels.Count-1]){
                    this.diagnostics.Add(new RelationalDiagnostic("REL0001","字下げの深さが、外側のどの塊ともそろっていない",marker));
                }
            }
            tokens.AddRange(lineTokens);
            var last=lineTokens[lineTokens.Count-1].Span;
            tokens.Add(new RelationalToken(RelationalTokenKind.NewLine,"",null,new RelationalSpan(last.End,last.End,last.Line,last.Column+last.Length)));
        }
        var end=new RelationalSpan(this.text.Length,this.text.Length,this.line,this.text.Length-this.lineStart+1);
        while(levels.Count>1){
            levels.RemoveAt(levels.Count-1);
            tokens.Add(new RelationalToken(RelationalTokenKind.Dedent,"",null,end));
        }
        tokens.Add(new RelationalToken(RelationalTokenKind.EndOfFile,"",null,end));
        return tokens.ToImmutable();
    }

    private bool IsIdentifierStart(int index){
        var c=this.text[index];
        if(c=='_'){
            return true;
        }
        switch(CharUnicodeInfo.GetUnicodeCategory(this.text,index)){
            case UnicodeCategory.UppercaseLetter:
            case UnicodeCategory.LowercaseLetter:
            case UnicodeCategory.TitlecaseLetter:
            case UnicodeCategory.ModifierLetter:
            case UnicodeCategory.OtherLetter:
            case UnicodeCategory.LetterNumber:
                return true;
            default:
                return false;
        }
    }

    private bool IsIdentifierPart(int index){
        if(this.IsIdentifierStart(index)){
            return true;
        }
        switch(CharUnicodeInfo.GetUnicodeCategory(this.text,index)){
            case UnicodeCategory.DecimalDigitNumber:
            case UnicodeCategory.ConnectorPunctuation:
            case UnicodeCategory.NonSpacingMark:
            case UnicodeCategory.SpacingCombiningMark:
            case UnicodeCategory.Format:
                return true;
            default:
                return false;
        }
    }

    private int CharLength(int index){
        if(char.IsHighSurrogate(this.text[index])&&index+1<this.text.Length&&char.IsLowSurrogate(this.text[index+1])){
            return 2;
        }
        return 1;
    }

    private char Peek(int offset){
        var index=this.position+offset;
        if(index<this.text.Length){
            return this.text[index];
        }
        return '\0';
    }

    private bool Accept(char c){
        if(this.Peek(0)==c){
            this.position++;
            return true;
        }
        return false;
    }

    private RelationalSpan SpanOf(int start,int length)=>new(start,start+length,this.line,start-this.lineStart+1);

    private RelationalToken Token(RelationalTokenKind kind,string text,object? value,int start)=>new(kind,text,value,this.SpanOf(start,this.position-start));

    private void Report(int start,int length,string message){
        this.diagnostics.Add(new RelationalDiagnostic("REL0001",message,this.SpanOf(start,length)));
    }
}
