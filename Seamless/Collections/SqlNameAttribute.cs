using System;
namespace Seamless.Database;

/// <summary>SQL 上の名前が C# の識別子と違うときだけ、その名前を指定する。</summary>
/// <remarks>
/// 付けなければ識別子(型名・メンバー名)を SQL の名前にする。スキーマ型・表やビューの行型・列のプロパティ・関数に共通で使う。
/// <see cref="KeyAttribute"/> と同じく、クライアントだけを参照する共有スキーマでも書けるようにこの部品に置く。
/// </remarks>
[AttributeUsage(AttributeTargets.Class|AttributeTargets.Struct|AttributeTargets.Property|AttributeTargets.Method,AllowMultiple=false,Inherited=false)]
public sealed class SqlNameAttribute(string name):Attribute{
    public string Name{get;}=name;
}
