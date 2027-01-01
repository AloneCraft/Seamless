# Seamless.Authentication

組織のアカウント（OIDC）のトークンを検証する.NET 10ライブラリ。サーバー側の操作権限は`Seamless.Security`で判定する。

`OidcTokenVerifier`はAPIアクセストークンを検証する。サーバーは接続してきた側の情報を信用せず、アクセストークンを自ら検証し、現在の所属と操作開始時の権限を確認する。`OidcAuthorizationSession`は検証した本人に束縛した認可セッションを扱う。

`OidcSignInRequest`は認可コード＋PKCEの要求を生成し、ブラウザーから戻ったURLを検証してアクセストークンを受け取る。

```csharp
using var request=await OidcSignInRequest.PrepareAsync(
    settings,loopbackRedirect,cancellationToken);
// request.StartUrlを利用者がブラウザーで開き、戻り先URLを受け取る。
var result=await request.CompleteAsync(callbackUri,cancellationToken);
```

戻り先URLの待ち受け、更新用資格情報の保存、サインインの再開と自動更新は、このライブラリにはない。呼び出し側がアクセストークンを用意する。開発用HTTPは明示的なLoopback設定だけで利用する。
