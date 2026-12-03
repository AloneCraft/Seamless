SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;

CREATE TABLE dbo.ArchiveRows (
    ColdRoomTemperatureID bigint NOT NULL PRIMARY KEY,
    ColdRoomSensorNumber int NOT NULL,
    RecordedWhen datetime2(7) NOT NULL,
    Temperature decimal(10,2) NOT NULL,
    ValidFrom datetime2(7) NOT NULL,
    ValidTo datetime2(7) NOT NULL
);
CREATE TABLE dbo.Sensors (SensorNumber int NOT NULL PRIMARY KEY, Payload varbinary(256) NOT NULL);

IF (SELECT COUNT(*) FROM sys.columns AS fixture INNER JOIN WideWorldImporters.sys.columns AS source
    ON source.object_id=OBJECT_ID(N'WideWorldImporters.Warehouse.ColdRoomTemperatures_Archive')
    AND source.column_id=fixture.column_id AND source.name COLLATE DATABASE_DEFAULT=fixture.name
    AND source.system_type_id=fixture.system_type_id AND source.max_length=fixture.max_length
    AND source.precision=fixture.precision AND source.scale=fixture.scale AND source.is_nullable=fixture.is_nullable
    WHERE fixture.object_id=OBJECT_ID(N'dbo.ArchiveRows'))<>6
    THROW 51000, 'Archive fixture column definitions differ from the source.', 1;

DECLARE @start datetime2(7) = '2020-01-01T00:00:00.1234567';
WITH Digit(d) AS (SELECT d FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS v(d)),
    Number(n) AS (SELECT a.d+10*b.d+100*c.d+1000*d.d+10000*e.d FROM Digit a CROSS JOIN Digit b CROSS JOIN Digit c CROSS JOIN Digit d CROSS JOIN Digit e)
INSERT dbo.ArchiveRows
SELECT n+1, n/2%100, DATEADD(second,n/2,@start), (n/2%401-200)/10.0,
       DATEADD(second,n/2,@start), DATEADD(second,n/2+60,@start)
FROM Number WHERE n<@Rows OPTION (MAXDOP 4);

INSERT dbo.Sensors
SELECT DISTINCT ColdRoomSensorNumber, CONVERT(varbinary(256),REPLICATE(CHAR(33+ColdRoomSensorNumber),ColdRoomSensorNumber+1))
FROM dbo.ArchiveRows WHERE ColdRoomSensorNumber<80 OPTION (MAXDOP 4);

EXEC(N'CREATE VIEW dbo.MatchedRows AS
    SELECT a.ColdRoomSensorNumber,a.RecordedWhen,a.Temperature,a.ValidFrom,a.ValidTo
    FROM dbo.ArchiveRows AS a WHERE a.ColdRoomSensorNumber<80;');
EXEC(N'CREATE VIEW dbo.JoinRows AS
    SELECT a.ColdRoomSensorNumber,a.RecordedWhen,a.Temperature,a.ValidFrom,a.ValidTo
    FROM dbo.ArchiveRows AS a INNER JOIN dbo.Sensors AS s ON a.ColdRoomSensorNumber=s.SensorNumber;');
EXEC(N'CREATE VIEW dbo.DistinctRows AS
    SELECT DISTINCT a.ColdRoomSensorNumber,a.RecordedWhen,a.Temperature,a.ValidFrom,a.ValidTo
    FROM dbo.ArchiveRows AS a INNER JOIN dbo.Sensors AS s ON a.ColdRoomSensorNumber=s.SensorNumber;');
EXEC(N'CREATE VIEW dbo.JoinBytes AS
    SELECT a.ColdRoomSensorNumber,a.RecordedWhen,a.Temperature,a.ValidFrom,a.ValidTo,s.Payload
    FROM dbo.ArchiveRows AS a INNER JOIN dbo.Sensors AS s ON a.ColdRoomSensorNumber=s.SensorNumber;');
EXEC(N'CREATE VIEW dbo.DistinctBytes AS
    SELECT DISTINCT a.ColdRoomSensorNumber,a.RecordedWhen,a.Temperature,a.ValidFrom,a.ValidTo,s.Payload
    FROM dbo.ArchiveRows AS a INNER JOIN dbo.Sensors AS s ON a.ColdRoomSensorNumber=s.SensorNumber;');

IF (SELECT COUNT_BIG(*) FROM dbo.ArchiveRows)<>@Rows OR (SELECT COUNT(*) FROM dbo.Sensors)<>80
    THROW 51000, 'Unexpected archive fixture input count.', 1;
IF (SELECT COUNT_BIG(*) FROM dbo.MatchedRows)<>@Rows*8/10 OR (SELECT COUNT_BIG(*) FROM dbo.JoinRows)<>@Rows*8/10
    OR (SELECT COUNT_BIG(*) FROM dbo.JoinBytes)<>@Rows*8/10
    THROW 51000, 'Unexpected archive fixture join match rate.', 1;
IF (SELECT COUNT_BIG(*) FROM dbo.DistinctRows)<>@Rows*4/10 OR (SELECT COUNT_BIG(*) FROM dbo.DistinctBytes)<>@Rows*4/10
    THROW 51000, 'Unexpected archive fixture duplicate rate.', 1;
COMMIT;
