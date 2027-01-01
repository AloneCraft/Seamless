using Seamless.Database;
namespace SeamlessDbApp.Schema{
    internal static partial class DatabaseGenerator;
    public sealed partial class ApplicationDatabase(DatabaseContainerOptions options):DatabaseContainer(options){
        public Schemas.Row Row=>new(this);
        public Schemas.Relational Relational=>new(this);
    }
}
namespace SeamlessDbApp.Schema.Schemas{
    public sealed partial class Row(DatabaseContainer database):DatabaseSchema(database);
    public sealed partial class Relational(DatabaseContainer database):DatabaseSchema(database);
}
namespace SeamlessDbApp.Schema.Tables.Row{
    public partial struct Parent0{
        [Key]public partial int Id0{get;}
        [Key]public partial int Id1{get;}
        public partial int Value{get;}
    }
    public partial struct Parent1{
        [Key]public partial int Id0{get;}
        [Key]public partial int Id1{get;}
        [Key]public partial int Id2{get;}
        public partial int Value{get;}
    }
    public partial struct Child0{
        [Key][ForeignKey<Parent0>][ForeignKey<Parent1>]public partial int Id0{get;}
        [ForeignKey<Parent0>][ForeignKey<Parent1>]public partial int Id1{get;}
        [ForeignKey<Parent1>]public partial int Id2{get;}
    }
    public partial struct AllKey{
        [Key]public partial int Id0{get;}
        [Key]public partial int Id1{get;}
        [Key]public partial int Id2{get;}
    }
    public partial struct AllForeignKey{
        [Key][ForeignKey<AllKey>]public partial int Id0{get;}
        [Key][ForeignKey<AllKey>]public partial int Id1{get;}
        [Key][ForeignKey<AllKey>]public partial int Id2{get;}
    }
    public partial struct Reverse{
        [Key][ForeignKey<Parent0>(nameof(Parent0.Id1))]public partial int Id0{get;}
        [Key][ForeignKey<Parent0>(nameof(Parent0.Id0))]public partial int Id1{get;}
    }
    public partial struct Shared{
        [Key][ForeignKey<Parent0>][ForeignKey<Parent1>]public partial int Id0{get;}
        [Key][ForeignKey<Parent0>][ForeignKey<Parent1>]public partial int Id1{get;}
        [Key][ForeignKey<Parent1>]public partial int Id2{get;}
        public partial string Label{get;}
    }
    public partial struct Link{
        [Key][ForeignKey<Parent0>(Name="From")]public partial int From0{get;}
        [Key][ForeignKey<Parent0>(Name="From")]public partial int From1{get;}
        [Key][ForeignKey<Parent0>(Name="To")]public partial int To0{get;}
        [Key][ForeignKey<Parent0>(Name="To")]public partial int To1{get;}
    }
    public partial struct 境界値{
        [Key]public partial int 番号{get;}
        public partial long 値{get;}
        public partial decimal 金額{get;}
        public partial string 説明{get;}
        public partial bool 有効{get;}
    }
}
namespace SeamlessDbApp.Schema.Relations.Relational{
    public partial struct Parent0{
        [Key]public partial int Id0{get;}
        [Key]public partial int Id1{get;}
        public partial int Value{get;}
    }
    public partial struct Parent1{
        [Key]public partial int Id0{get;}
        [Key]public partial int Id1{get;}
        [Key]public partial int Id2{get;}
        public partial int Value{get;}
    }
    public partial struct Child0{
        [Key][ForeignKey<Parent0>(Name="Rel_Child0_Parent0")][ForeignKey<Parent1>(Name="Rel_Child0_Parent1")]public partial int Id0{get;}
        [ForeignKey<Parent0>(Name="Rel_Child0_Parent0")][ForeignKey<Parent1>(Name="Rel_Child0_Parent1")]public partial int Id1{get;}
        [ForeignKey<Parent1>(Name="Rel_Child0_Parent1")]public partial int Id2{get;}
    }
    public partial struct AllKey{
        [Key]public partial int Id0{get;}
        [Key]public partial int Id1{get;}
        [Key]public partial int Id2{get;}
    }
    public partial struct AllForeignKey{
        [Key][ForeignKey<AllKey>(Name="Rel_AllForeignKey_AllKey")]public partial int Id0{get;}
        [Key][ForeignKey<AllKey>(Name="Rel_AllForeignKey_AllKey")]public partial int Id1{get;}
        [Key][ForeignKey<AllKey>(Name="Rel_AllForeignKey_AllKey")]public partial int Id2{get;}
    }
    public partial struct Reverse{
        [Key][ForeignKey<Parent0>(nameof(Parent0.Id1), Name="Rel_Reverse_Parent0")]public partial int Id0{get;}
        [Key][ForeignKey<Parent0>(nameof(Parent0.Id0), Name="Rel_Reverse_Parent0")]public partial int Id1{get;}
    }
    public partial struct Shared{
        [Key][ForeignKey<Parent0>(Name="Rel_Shared_Parent0")][ForeignKey<Parent1>(Name="Rel_Shared_Parent1")]public partial int Id0{get;}
        [Key][ForeignKey<Parent0>(Name="Rel_Shared_Parent0")][ForeignKey<Parent1>(Name="Rel_Shared_Parent1")]public partial int Id1{get;}
        [Key][ForeignKey<Parent1>(Name="Rel_Shared_Parent1")]public partial int Id2{get;}
        public partial string Label{get;}
    }
    public partial struct Link{
        [Key][ForeignKey<Parent0>(Name="Rel_From")]public partial int From0{get;}
        [Key][ForeignKey<Parent0>(Name="Rel_From")]public partial int From1{get;}
        [Key][ForeignKey<Parent0>(Name="Rel_To")]public partial int To0{get;}
        [Key][ForeignKey<Parent0>(Name="Rel_To")]public partial int To1{get;}
    }
    public partial struct 境界値{
        [Key]public partial int 番号{get;}
        public partial long 値{get;}
        public partial decimal 金額{get;}
        public partial string 説明{get;}
        public partial bool 有効{get;}
    }
}
