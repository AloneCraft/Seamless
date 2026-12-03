using System.Text.Json;
using MemoryPack;
using Microsoft.Data.SqlClient;
using Seamless.Database;
using Seamless.Transactions;

var connectionString = Environment.GetEnvironmentVariable("SEAMLESS_ADVENTUREWORKS_CONNECTION")
    ?? throw new InvalidOperationException("SEAMLESS_ADVENTUREWORKS_CONNECTION を設定してください。");
using var sql = new SqlConnection(connectionString);
sql.Open();
if (sql.Database != "AdventureWorks2016")
    throw new InvalidOperationException("AdventureWorks2016 に接続してください。");

const string OfficialQuery = "SELECT BusinessEntityID, SalesQuota, SalesYTD FROM Sales.vSalesPerson";
using var db = new AdventureWorksDb(new DatabaseContainerOptions());
await using (var tx = await db.BeginTransactionAsync())
{
    foreach (var row in Read("SELECT BusinessEntityID, TerritoryID, SalesQuota, SalesYTD FROM Sales.SalesPerson", (r, i) => new SalesPerson(i, r.GetInt32(0), r.IsDBNull(1) ? null : r.GetInt32(1), r.IsDBNull(2) ? null : r.GetDecimal(2), r.GetDecimal(3))))
        tx.SalesPeople[row.RowId] = row;
    foreach (var row in Read("SELECT BusinessEntityID FROM HumanResources.Employee", (r, i) => new Employee(i, r.GetInt32(0))))
        tx.Employees[row.RowId] = row;
    foreach (var row in Read("SELECT BusinessEntityID FROM Person.Person", (r, i) => new Person(i, r.GetInt32(0))))
        tx.People[row.RowId] = row;
    foreach (var row in Read("SELECT BusinessEntityID, AddressID FROM Person.BusinessEntityAddress", (r, i) => new EntityAddress(i, r.GetInt32(0), r.GetInt32(1))))
        tx.EntityAddresses[row.RowId] = row;
    foreach (var row in Read("SELECT AddressID, StateProvinceID FROM Person.Address", (r, i) => new Address(i, r.GetInt32(0), r.GetInt32(1))))
        tx.Addresses[row.RowId] = row;
    foreach (var row in Read("SELECT StateProvinceID, CountryRegionCode FROM Person.StateProvince", (r, i) => new Province(i, r.GetInt32(0), r.GetString(1))))
        tx.Provinces[row.RowId] = row;
    foreach (var row in Read("SELECT CountryRegionCode FROM Person.CountryRegion", (r, i) => new Country(i, r.GetString(0))))
        tx.Countries[row.RowId] = row;
    foreach (var row in Read("SELECT TerritoryID FROM Sales.SalesTerritory", (r, i) => new Territory(i, r.GetInt32(0))))
        tx.Territories[row.RowId] = row;
    foreach (var row in Read("SELECT BusinessEntityID FROM Person.EmailAddress", (r, i) => new Email(i, r.GetInt32(0))))
        tx.Emails[row.RowId] = row;
    foreach (var row in Read("SELECT BusinessEntityID, PhoneNumberTypeID FROM Person.PersonPhone", (r, i) => new Phone(i, r.GetInt32(0), r.GetInt32(1))))
        tx.Phones[row.RowId] = row;
    foreach (var row in Read("SELECT PhoneNumberTypeID FROM Person.PhoneNumberType", (r, i) => new PhoneType(i, r.GetInt32(0))))
        tx.PhoneTypes[row.RowId] = row;
    await tx.CommitAsync();
}
await using var reader = await db.BeginReadOnlyTransactionAsync();
var fromSeamless = reader.SalesPeopleView().ToArray();
var fromSql = Read(OfficialQuery, (r, _) => new SalesRow(
    r.GetInt32(0), r.IsDBNull(1) ? null : r.GetDecimal(1), r.GetDecimal(2))).ToArray();

SalesRow[] Ordered(SalesRow[] rows) => rows.OrderBy(x => x.BusinessEntityID)
    .ThenBy(x => x.SalesQuota).ThenBy(x => x.SalesYTD).ToArray();
if (fromSql.Length == 0 || !Ordered(fromSql).SequenceEqual(Ordered(fromSeamless)))
    throw new InvalidOperationException("Sales.vSalesPerson の行または重複件数が一致しません。");
Console.WriteLine(JsonSerializer.Serialize(new
{
    Dataset = sql.Database, View = "Sales.vSalesPerson", SqlServer = sql.ServerVersion,
    Rows = fromSeamless.Length, NullQuota = fromSeamless.Count(row => row.SalesQuota is null),
    Examples = Ordered(fromSeamless).Take(3)
}, new JsonSerializerOptions { WriteIndented = true }));

IEnumerable<T> Read<T>(string query, Func<SqlDataReader, int, T> convert)
{
    using var cmd = new SqlCommand(query, sql);
    using var rows = cmd.ExecuteReader();
    for (var row = 0; rows.Read(); row++)
        yield return convert(rows, row);
}

internal static partial class DatabaseGenerator;

public sealed partial class AdventureWorksDb(DatabaseContainerOptions options) : DatabaseContainer(options)
{
    public Table<int, SalesPerson> SalesPeople => this.Table<int, SalesPerson>(static row => row.RowId);
    public Table<int, Employee> Employees => this.Table<int, Employee>(static row => row.RowId);
    public Table<int, Person> People => this.Table<int, Person>(static row => row.RowId);
    public Table<int, EntityAddress> EntityAddresses => this.Table<int, EntityAddress>(static row => row.RowId);
    public Table<int, Address> Addresses => this.Table<int, Address>(static row => row.RowId);
    public Table<int, Province> Provinces => this.Table<int, Province>(static row => row.RowId);
    public Table<int, Country> Countries => this.Table<int, Country>(static row => row.RowId);
    public Table<int, Territory> Territories => this.Table<int, Territory>(static row => row.RowId);
    public Table<int, Email> Emails => this.Table<int, Email>(static row => row.RowId);
    public Table<int, Phone> Phones => this.Table<int, Phone>(static row => row.RowId);
    public Table<int, PhoneType> PhoneTypes => this.Table<int, PhoneType>(static row => row.RowId);
}

[MemoryPackable]
public partial record struct SalesPerson(int RowId, int BusinessEntityID, int? TerritoryID, decimal? SalesQuota, decimal SalesYTD);
[MemoryPackable]
public partial record struct Employee(int RowId, int BusinessEntityID);
[MemoryPackable]
public partial record struct Person(int RowId, int BusinessEntityID);
[MemoryPackable]
public partial record struct EntityAddress(int RowId, int BusinessEntityID, int AddressID);
[MemoryPackable]
public partial record struct Address(int RowId, int AddressID, int StateProvinceID);
[MemoryPackable]
public partial record struct Province(int RowId, int StateProvinceID, string CountryRegionCode);
[MemoryPackable]
public partial record struct Country(int RowId, string CountryRegionCode);
[MemoryPackable]
public partial record struct Territory(int RowId, int TerritoryID);
[MemoryPackable]
public partial record struct Email(int RowId, int BusinessEntityID);
[MemoryPackable]
public partial record struct Phone(int RowId, int BusinessEntityID, int PhoneNumberTypeID);
[MemoryPackable]
public partial record struct PhoneType(int RowId, int PhoneNumberTypeID);

public record SalesRow(int BusinessEntityID, decimal? SalesQuota, decimal SalesYTD);

public static class SalesViews
{
    // LEFT JOIN を含む結合の多重度を保ち、比較に必要な3列を返す。
    public static IEnumerable<SalesRow> SalesPeopleView(this AdventureWorksDb.IReader db)
    {
        var people = db.SalesPeople
            .Join(db.Employees,s => s.BusinessEntityID,e => e.BusinessEntityID,(s,_) => s)
            .Join(db.People,s => s.BusinessEntityID,p => p.BusinessEntityID,(s,_) => s)
            .Join(db.EntityAddresses,s => s.BusinessEntityID,a => a.BusinessEntityID,(s,a) => (s,a))
            .Join(db.Addresses,x => x.a.AddressID,a => a.AddressID,(x,a) => (x.s,a.StateProvinceID))
            .Join(db.Provinces,x => x.StateProvinceID,p => p.StateProvinceID,(x,p) => (x.s,p.CountryRegionCode))
            .Join(db.Countries,x => x.CountryRegionCode,c => c.CountryRegionCode,(x,_) => x.s);
        return people
            .LeftJoin(db.Territories,s => s.TerritoryID,t => (int?)t.TerritoryID,(s,_) => s)
            .LeftJoin(db.Emails,s => s.BusinessEntityID,e => e.BusinessEntityID,(s,_) => s)
            .LeftJoin(db.Phones.Select(p => (Phone?)p),s => (int?)s.BusinessEntityID,p => p?.BusinessEntityID,(s,p) => (s,p))
            .LeftJoin(db.PhoneTypes,x => x.p?.PhoneNumberTypeID,t => (int?)t.PhoneNumberTypeID,
                (x,_) => new SalesRow(x.s.BusinessEntityID,x.s.SalesQuota,x.s.SalesYTD));
    }
}
