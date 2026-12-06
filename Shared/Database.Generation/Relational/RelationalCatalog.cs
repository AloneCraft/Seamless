using System;
using System.Collections.Immutable;
namespace Shared.Database.Generation;

/// <summary>DB にある物の種類。`.rel` が読めるのは <see cref="Relation"/> だけ(言語仕様1章)。</summary>
internal enum RelationalCatalogKind{
    Relation,
    Table,
    /// <summary>取引を通さない表(<c>Set&lt;T&gt;</c>)。</summary>
    DirectSet,
    /// <summary>C# で手書きしたビュー。</summary>
    View,
    /// <summary>C# で手書きした関数。</summary>
    Function,
    /// <summary>取り込んだ DB の物。</summary>
    Imported,
}

/// <summary>DB にある物1つ。<see cref="Schema"/> は無ければ null。<see cref="Heading"/> は Relation のときだけ使う。</summary>
internal sealed record RelationalCatalogObject(string? Schema,string Name,RelationalCatalogKind Kind,RelationalHeading Heading){
    public string QualifiedName=>RelationalCatalog.Qualify(this.Schema,this.Name);
}

/// <summary>
/// 1つの DB について、`.rel` の束縛に要る情報。Roslyn からの作り方は段階3で足す。
/// <see cref="ResolveType"/> は、引数の型に書いた組み込みでない型の名前(<c>System.Guid</c> など)を型に直す。見つからなければ null。
/// </summary>
internal sealed record RelationalCatalog(ImmutableArray<RelationalCatalogObject>Objects,Func<string,RelationalType?>ResolveType){
    public static string Qualify(string? schema,string name){
        if(string.IsNullOrEmpty(schema)){
            return name;
        }
        return schema+"."+name;
    }
}

/// <summary>束縛に渡す `.rel` ファイル1つ。<see cref="Schema"/> はフォルダで決まるスキーマ(言語仕様6.8)。無ければ null。</summary>
internal sealed record RelationalSourceFile(string Path,string? Schema,RelationalFile File);
