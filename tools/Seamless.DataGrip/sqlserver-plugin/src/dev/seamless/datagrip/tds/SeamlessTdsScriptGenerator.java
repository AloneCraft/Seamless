package dev.seamless.datagrip.tds;

import com.intellij.database.Dbms;
import com.intellij.database.dialects.base.generator.*;
import com.intellij.database.dialects.mssql.generator.MsExecuteGenerator;
import com.intellij.database.dialects.mssql.generator.MsScriptGenerator;
import com.intellij.database.dialects.mssql.generator.MsScriptGeneratorHelper;
import com.intellij.database.dialects.mssql.generator.TsqlScriptGeneratorBase;
import com.intellij.database.model.ArgumentDirection;
import com.intellij.database.model.DasRoutine;
import com.intellij.database.model.basic.BasicElement;
import com.intellij.database.model.basic.BasicRoutine;
import com.intellij.database.util.DasUtil;
import kotlin.Unit;

public final class SeamlessTdsScriptGenerator extends TsqlScriptGeneratorBase {
    private final MsScriptGenerator sqlServer = new MsScriptGenerator(Dbms.MSSQL);

    public SeamlessTdsScriptGenerator(Dbms dbms) { super(dbms); }

    @Override public MsScriptGeneratorHelper getGeneratorHelper() { return sqlServer.getGeneratorHelper(); }

    @Override public AbstractCodeGenerator createEnableDisableGenerator(ScriptingContext context) {
        return sqlServer.createEnableDisableGenerator(context);
    }

    @Override public AbstractCodeGenerator createExecuteGenerator(ScriptingContext context) {
        return new BaseExecuteGenerator(context) {
            private final MsExecuteGenerator ordinary = new MsExecuteGenerator(context);

            @Override public Operation makeExecuteOperation(BasicElement element, Operation parent) {
                if (element instanceof BasicRoutine routine && isParameterlessScalar(routine)) {
                    return super.makeExecuteOperation(element, parent);
                }
                return ordinary.makeExecuteOperation(element, parent);
            }

            @Override protected void generateRoutine(ElementProducer<BasicRoutine> producer) {
                var routine = producer.getElement();
                var schema = DasUtil.getSchema(routine);
                newCoding(code -> {
                    code.unaryPlus("SELECT " + identifier(schema) + "." + identifier(routine.getName()) + "() AS result");
                    return Unit.INSTANCE;
                });
            }
        };
    }

    private static boolean isParameterlessScalar(BasicRoutine routine) {
        if (routine.getRoutineKind() != DasRoutine.Kind.FUNCTION || routine.getReturnArgument() == null) return false;
        for (var argument : routine.getArguments()) {
            if (argument.getArgumentDirection() != ArgumentDirection.RETURN) return false;
        }
        return true;
    }

    private static String identifier(String name) {
        return "[" + name.replace("]", "]]") + "]";
    }
}
