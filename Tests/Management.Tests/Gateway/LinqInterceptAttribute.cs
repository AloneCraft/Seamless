namespace Seamless.FLinq;

/// <summary>共通の正解の試験の部品が付けている印。このプロジェクトでは LINQ を書き換えないので、印だけを置く。</summary>
[AttributeUsage(AttributeTargets.All,AllowMultiple=true)]
internal sealed class LinqInterceptAttribute(bool on):Attribute{
    public bool On=>on;
}
