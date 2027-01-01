namespace Seamless.Database.Gateway.Authorization;

/// <summary>認可された範囲の外を SQL が参照した。TDS では 229 として返す。</summary>
internal sealed class SqlAccessDeniedException(string message):Exception(message);
