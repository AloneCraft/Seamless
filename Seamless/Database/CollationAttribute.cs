namespace Seamless.Database;

/// <summary>文字列列に使用する照合順序を指定する。</summary>
[AttributeUsage(AttributeTargets.Property|AttributeTargets.Field,Inherited=false)]
public sealed class CollationAttribute(string name):Attribute{
    public string Name{get;}=name;
}
