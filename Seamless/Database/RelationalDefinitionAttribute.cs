namespace Seamless.Database;

/// <summary>
/// 関係代数言語(<c>.rel</c>)の定義から DB の生成器が訳した、Relation ビュー・Relation 関数の拡張メンバーに付ける目印。
/// </summary>
/// <remarks>
/// 訳した後は普通のビュー・関数と同じ形になるので、目録はこの目印で出どころが <c>.rel</c> であることを見分ける
/// (Document/関係代数言語/RelationとManagerの設計.md の6)。公開済みの DLL からも読めるので、Gateway に接続した Manager でも分けられる。
/// 名前は持たない。名前とスキーマは拡張メンバーそのものから決まる。
/// </remarks>
[AttributeUsage(AttributeTargets.Property|AttributeTargets.Method,AllowMultiple=false)]
public sealed class RelationalDefinitionAttribute:Attribute;
