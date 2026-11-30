namespace Seamless.Application.ServerSchema.TableRules;

internal static partial class Item{
    private static class Default{
        public static byte State=>3;
    }
    private static class Check{
        public static bool ValidState(global::Seamless.Application.Schema.Tables.Item row)=>row.State>0;
    }
    private static class AfterInsert{
        public static void RecordRegistration(ApplicationDatabase db,global::Seamless.Database.RowChanges<global::Seamless.Application.Schema.Tables.Item> changes){
            foreach(var row in changes.Inserted){
                db.Registrations.Insert(new(new(row.Id),row.Kind,"registered",row.State));
            }
        }
    }
}
