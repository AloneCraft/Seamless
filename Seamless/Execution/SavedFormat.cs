using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Seamless.Collections;
namespace Seamless.Execution;
/// <summary>
/// 保存の目録（store.json）に1つ置く、形の記録。保存したときの .NET とライブラリの版と、表ごとの行の形を持つ。
/// 設計：Document/refactoring-designs/20261226-版が変わったときのDBの移行.md の4章
/// </summary>
/// <param name="Number">Seamless の保存形式の番号。製品の版とは別で、形を変えたときだけ増やす。</param>
/// <param name="Dotnet">.NET の大きい版。これが違う保存は開かない。</param>
/// <param name="Runtimes">この保存を書いたことのある、.NET の正確な版。</param>
/// <param name="Cpus">この保存を書いたことのある CPU の種類。</param>
/// <param name="Libraries">保存の形に関わるライブラリと、この保存を書いたことのある正確な版。</param>
/// <param name="SampleRule">見本の作り方の番号。</param>
/// <param name="Rows">子資源の名前と、その行の形。行の型が分からない子資源は入れない。</param>
internal sealed record SavedFormat(int Number,int Dotnet,string[] Runtimes,string[] Cpus,Dictionary<string,string[]> Libraries,int SampleRule,Dictionary<string,RowShape> Rows){
    internal const int CurrentNumber=5;
    private const string MemoryPackName="MemoryPack";
    private static readonly string Runtime=Environment.Version.ToString();
    private static readonly string Cpu=RuntimeInformation.ProcessArchitecture.ToString();
    private static readonly string MemoryPackVersion=ReadMemoryPackVersion();
    internal const string NoTool="別の版へ移すにはデータ移行ツールが必要ですが、ツールはまだ用意されていません。";
    /// <summary>今の版の記録。<paramref name="saved"/> があれば、前に使った版も残す。</summary>
    internal static SavedFormat Create(SavedFormat? saved,Dictionary<string,RowShape> rows)=>new(
        CurrentNumber,Environment.Version.Major,Join(saved?.Runtimes,Runtime),Join(saved?.Cpus,Cpu),
        new(StringComparer.Ordinal){[MemoryPackName]=Join(saved?.Libraries.GetValueOrDefault(MemoryPackName),MemoryPackVersion)},
        RowShape.SampleRule,rows);
    private static string[] Join(string[]? versions,string current){
        if(versions is null){
            return [current];
        }else if(versions.Contains(current)){
            return versions;
        }else{
            return [..versions,current];
        }
    }
    /// <summary>今の .NET、CPU、ライブラリの正確な版が、どれも記録にあるか。なければ、形が変わっていないかを見本で確かめる。</summary>
    internal bool KnowsCurrentVersions=>this.Runtimes.Contains(Runtime)&&this.Cpus.Contains(Cpu)&&this.Libraries.GetValueOrDefault(MemoryPackName)?.Contains(MemoryPackVersion)==true;
    /// <summary>この版で開いてよい保存かを確かめる。ファイルには触らない。</summary>
    /// <param name="ignoresDotnet">.NET の大きい版の違いを止めない。元のファイルを変えずに読むだけの入口（<see cref="Store.OpenForReading"/>）だけで使う。</param>
    internal static SavedFormat Check(SavedFormat? saved,string path,bool ignoresDotnet=false){
        if(saved is null){
            throw new InvalidDataException($"この保存には、.NET の版と保存の形の記録がありません。記録を入れる前に作られた開発用の DB は開けないので、作り直してください。残したいデータは、保存したときのアプリで取り出してください。ファイルは変更していません。場所: {path}");
        }else if(saved.Runtimes is null||saved.Cpus is null||saved.Libraries is null||saved.Rows is null){
            throw new InvalidDataException($"'{path}' has an incomplete format record.");
        }else if(saved.Dotnet!=Environment.Version.Major&&!ignoresDotnet){
            throw new InvalidDataException(WrongDotnet("DB",saved.Dotnet)+$" 場所: {path}");
        }else if(saved.Number!=CurrentNumber||saved.SampleRule!=RowShape.SampleRule){
            throw new InvalidDataException($"この DB の保存形式は {saved.Number}（見本の作り方 {saved.SampleRule}）で、今の Seamless の保存形式は {CurrentNumber}（見本の作り方 {RowShape.SampleRule}）です。ファイルは変更していません。開くには、保存したときの Seamless を使ってください。{NoTool} 場所: {path}");
        }else{
            return saved;
        }
    }
    /// <summary>この版では直接開けない理由。なければ空。.NET とライブラリの小さい版だけの違いは、開くときに見本で確かめるので含めない。</summary>
    internal static IEnumerable<string> FindMigrationReasons(SavedFormat? saved){
        if(saved is null){
            yield return "保存に、.NET の版と保存の形の記録がありません。";
            yield break;
        }else{
        }
        if(saved.Dotnet!=Environment.Version.Major){
            yield return $".NET の大きい版が違います。保存は {saved.Dotnet}、このホストは {Environment.Version.Major} です。";
        }else{
        }
        if(saved.Number!=CurrentNumber||saved.SampleRule!=RowShape.SampleRule){
            yield return $"保存形式の番号が違います。保存は {saved.Number}（見本の作り方 {saved.SampleRule}）、このホストは {CurrentNumber}（見本の作り方 {RowShape.SampleRule}）です。";
        }else{
        }
    }
    /// <summary>.NET の大きい版が違うときの文。DB とバックアップで使う。</summary>
    internal static string WrongDotnet(string what,int dotnet)=>
        $"この{what}は .NET {dotnet} で保存されています。今のアプリは .NET {Environment.Version.Major} です。保存したデータは、同じ大きい版の .NET でだけ開けます。ファイルは変更していません。開くには .NET {dotnet} で動くアプリを使ってください。{NoTool}";
    /// <summary>今の版が書く行の形が、保存したときと同じかを確かめる。</summary>
    internal void CheckRows(string name,RowShape current,string path){
        if(!this.Rows.TryGetValue(name,out var rows)){
            throw new InvalidDataException($"'{name}' の行の形の記録がありません。この表は開けません。場所: {path}");
        }else if(rows.Difference(current) is {} reason){
            throw new InvalidDataException($"'{name}' の保存の形が、保存したときと違います。{reason} この表のファイルは変更していません。保存したとき: {this.Describe()}。今: .NET {Runtime}、{Cpu}、{MemoryPackName} {MemoryPackVersion}。行の型を変えていないのに形が違うときは、保存したときの版のアプリを使ってください。{NoTool} 場所: {path}");
        }else{
        }
    }
    private string Describe()=>$".NET {string.Join(" / ",this.Runtimes)}、{string.Join(" / ",this.Cpus)}、{string.Join("、",this.Libraries.Select(static library=>library.Key+" "+string.Join(" / ",library.Value)))}";
    private static string ReadMemoryPackVersion(){
        var assembly=typeof(global::MemoryPack.MemoryPackSerializer).Assembly;
        var version=assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion??assembly.GetName().Version!.ToString();
        // 後ろに付くコミットの番号は、版の区別に使わない
        return version.Split('+')[0];
    }
}
