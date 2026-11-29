using System.Text.Json;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Seamless.Database.Rdbms;
using Seamless.Database.Transfer;

namespace Seamless.Database.Compilation;

// 公開 DLL と同じビルド入力からビューを解析する。旧 DLL の原文属性は対象名の照合にだけ使う。
internal sealed record PublishedSqlObjects(NativeSourceFile[] Files,string[] Defines,bool CheckOverflow=false){
    internal const string GatewayAuthorPath="Manager/Definition.cs";
    internal const string Resource="Seamless.PublishedDatabaseSources.json";
    internal const string SdkDefinesResource="Seamless.PublishedDatabaseDefines.txt";
    internal ResourceDescription AsResource()=>new(Resource,()=>new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(this)),false);
}
