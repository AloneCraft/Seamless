package dev.seamless.datagrip.tds;

import com.intellij.database.Dbms;
import com.intellij.database.dialects.DatabaseDialectEx;
import com.intellij.database.dialects.base.LimitPlace;
import com.intellij.database.dialects.mssql.MsDmlHelper;
import com.intellij.database.dialects.mssql.TsqlDmlHelper;
import com.intellij.database.model.DasObject;
import com.intellij.database.model.DasTable;
import com.intellij.database.util.DdlBuilder;
import com.intellij.database.util.Version;

public final class SeamlessTdsDmlHelper extends TsqlDmlHelper {
    private final MsDmlHelper sqlServer = new MsDmlHelper(Dbms.MSSQL);

    public SeamlessTdsDmlHelper(Dbms dbms) { super(dbms); }

    @Override public boolean hasRowId(DasTable table, Version version) { return false; }
    @Override public boolean getSupportsInsertDefaultValues() { return sqlServer.getSupportsInsertDefaultValues(); }
    @Override public boolean supportsOffset(DasObject object) { return sqlServer.supportsOffset(object); }
    @Override public LimitPlace getPlaceForLimit(DasObject object) { return sqlServer.getPlaceForLimit(object); }

    @Override public DdlBuilder appendLimit(DasObject object, DdlBuilder builder, DatabaseDialectEx dialect,
                                             int limit, int offset, boolean hasOrderBy, boolean withTies) {
        return sqlServer.appendLimit(object, builder, dialect, limit, offset, hasOrderBy, withTies);
    }
}
