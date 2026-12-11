package dev.seamless.datagrip.tds;

import com.intellij.database.Dbms;

public final class SeamlessTdsDbms {
    public static final Dbms INSTANCE = Dbms.create("SEAMLESS_TDS", "SeamlessDB (SQL Server)",
            Dbms.MSSQL::getIcon, "(?i)(?:jdbc:seamless-sqlserver://.*|dev\\.seamless\\.jdbc\\.SeamlessSqlServerDriver)");

    private SeamlessTdsDbms() { }
}
