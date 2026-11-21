package dev.seamless.jdbc;

import java.lang.reflect.InvocationHandler;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.lang.reflect.Proxy;
import java.sql.Connection;
import java.sql.DatabaseMetaData;
import java.sql.Driver;
import java.sql.DriverPropertyInfo;
import java.sql.ResultSet;
import java.sql.SQLException;
import java.sql.SQLFeatureNotSupportedException;
import java.util.Properties;
import java.util.logging.Logger;

/** DataGrip の JDBC カタログで SQL Server の番号付きルーチンを分類する。 */
public final class SeamlessSqlServerDriver implements Driver {
    private final Driver driver;

    public SeamlessSqlServerDriver() throws SQLException {
        try {
            driver = (Driver) Class.forName("com.microsoft.sqlserver.jdbc.SQLServerDriver")
                    .getConstructor().newInstance();
        } catch (ReflectiveOperationException error) {
            throw new SQLException("Microsoft SQL Server JDBC driver is required", error);
        }
    }

    @Override public Connection connect(String url, Properties properties) throws SQLException {
        Connection connection = driver.connect(url, properties);
        if (connection == null) return null;
        return proxy(Connection.class, (wrapper, method, args) -> {
            if (method.getName().equals("getMetaData")) {
                return metadata(connection.getMetaData(), (Connection) wrapper);
            }
            return invoke(connection, method, args);
        });
    }

    private static DatabaseMetaData metadata(DatabaseMetaData source, Connection connection) {
        return proxy(DatabaseMetaData.class, (wrapper, method, args) -> {
            String name = method.getName();
            if (name.equals("getConnection")) return connection;
            Object result = invoke(source, method, args);
            return switch (name) {
                case "getProcedures" -> routines((ResultSet) result, true, true);
                case "getProcedureColumns" -> routines((ResultSet) result, true, false);
                case "getFunctions", "getFunctionColumns" -> routines((ResultSet) result, false, false);
                default -> result;
            };
        });
    }

    private static ResultSet routines(ResultSet source, boolean procedures, boolean procedureList) {
        return proxy(ResultSet.class, (wrapper, method, args) -> {
            // DataGrip の JDBC イントロスペクターは列 8 の HAS_RESULT を関数と解釈する。
            // 一覧でのみ、番号 ;1 で判定した SQL 手続きを DataGrip の PROCEDURE 区分へ写す。
            if (procedureList && args != null && args.length >= 1
                    && (Integer.valueOf(8).equals(args[0]) || "PROCEDURE_TYPE".equalsIgnoreCase(String.valueOf(args[0])))) {
                switch (method.getName()) {
                    case "getShort", "getInt", "getLong", "getString", "getObject" -> {
                        source.getShort(8);
                        int kind = DatabaseMetaData.procedureNoResult;
                        Class<?> wanted = method.getReturnType();
                        if (args.length == 2 && args[1] instanceof Class<?> target) wanted = target;
                        if (wanted == int.class || wanted == Integer.class) return kind;
                        if (wanted == long.class || wanted == Long.class) return (long) kind;
                        if (wanted == String.class) return Integer.toString(kind);
                        return (short) kind;
                    }
                }
            }
            if (!method.getName().equals("next")) return invoke(source, method, args);
            while (source.next()) {
                // PROCEDURE_NAME と FUNCTION_NAME はともに JDBC の第 3 列。
                String name = source.getString(3);
                if (name != null && name.endsWith(procedures ? ";1" : ";0")) return true;
            }
            return false;
        });
    }

    private static Object invoke(Object target, Method method, Object[] args) throws Throwable {
        try {
            return method.invoke(target, args);
        } catch (InvocationTargetException error) {
            throw error.getCause();
        }
    }

    private static <T> T proxy(Class<T> type, InvocationHandler handler) {
        return type.cast(Proxy.newProxyInstance(SeamlessSqlServerDriver.class.getClassLoader(), new Class<?>[]{type}, handler));
    }

    @Override public boolean acceptsURL(String url) throws SQLException { return driver.acceptsURL(url); }
    @Override public DriverPropertyInfo[] getPropertyInfo(String url, Properties info) throws SQLException {
        return driver.getPropertyInfo(url, info);
    }
    @Override public int getMajorVersion() { return driver.getMajorVersion(); }
    @Override public int getMinorVersion() { return driver.getMinorVersion(); }
    @Override public boolean jdbcCompliant() { return driver.jdbcCompliant(); }
    @Override public Logger getParentLogger() throws SQLFeatureNotSupportedException { return driver.getParentLogger(); }
}
