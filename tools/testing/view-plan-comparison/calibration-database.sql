USE [master];
GO
IF DB_ID(N'校正確認用') IS NULL
BEGIN
    DECLARE @data nvarchar(4000) = CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultDataPath'));
    DECLARE @log nvarchar(4000) = CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultLogPath'));
    IF @data IS NULL OR @log IS NULL
        THROW 51000, N'専用インスタンスのデータとログの配置を取得できません。', 1;
    IF RIGHT(@data, 1) NOT IN (N'/', N'\') SET @data += N'/';
    IF RIGHT(@log, 1) NOT IN (N'/', N'\') SET @log += N'/';
    DECLARE @create nvarchar(max) =
        N'CREATE DATABASE [校正確認用] ON PRIMARY (NAME=N''SeamlessCalibration_data'', FILENAME=N'''
        + REPLACE(@data + N'SeamlessCalibration.mdf', N'''', N'''''')
        + N''') LOG ON (NAME=N''SeamlessCalibration_log'', FILENAME=N'''
        + REPLACE(@log + N'SeamlessCalibration_log.ldf', N'''', N'''''') + N''')';
    EXEC sys.sp_executesql @create;
    EXEC [校正確認用].sys.sp_addextendedproperty
        @name=N'SeamlessCalibrationFixture', @value=N'view-calibration-20261203-v1';
END;
GO
USE [校正確認用];
GO
IF NOT EXISTS (SELECT 1 FROM sys.extended_properties
    WHERE class=0 AND name=N'SeamlessCalibrationFixture'
      AND CONVERT(nvarchar(128), value)=N'view-calibration-20261203-v1')
    THROW 51001, N'同名のDBはこの比較用データベースではありません。', 1;
IF NOT EXISTS (SELECT 1 FROM sys.database_files WHERE type=0 AND name=N'SeamlessCalibration_data')
   OR NOT EXISTS (SELECT 1 FROM sys.database_files WHERE type=1 AND name=N'SeamlessCalibration_log')
    THROW 51002, N'比較用データベースの保存先が一致しません。', 1;
IF (SELECT snapshot_isolation_state FROM sys.databases WHERE database_id=DB_ID())<>1
    ALTER DATABASE [校正確認用] SET ALLOW_SNAPSHOT_ISOLATION ON;
GO
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.CalibrationFixture', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CalibrationFixture (VersionNumber int NOT NULL PRIMARY KEY);
    CREATE TABLE dbo.Scenario (Id int NOT NULL PRIMARY KEY, Cutoff int NOT NULL);
    CREATE TABLE dbo.Dimension (Id int NOT NULL PRIMARY KEY, Category int NOT NULL, Payload nvarchar(96) NOT NULL);
    CREATE TABLE dbo.Probe (Id int NOT NULL PRIMARY KEY, GroupId int NOT NULL, KeyId int NULL, SortValue int NOT NULL);
    CREATE TABLE dbo.Membership (Id int NOT NULL PRIMARY KEY, KeyId int NULL);
    CREATE INDEX IX_Probe_Group_Sort ON dbo.Probe(GroupId, SortValue);

    INSERT dbo.Scenario VALUES (1,64),(2,8192),(3,32768);
    WITH digit AS (SELECT d FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) v(d)),
    numbers AS (
        SELECT 1+a.d+10*b.d+100*c.d+1000*d.d+10000*e.d AS n
        FROM digit a CROSS JOIN digit b CROSS JOIN digit c CROSS JOIN digit d CROSS JOIN digit e
    )
    INSERT dbo.Dimension(Id,Category,Payload)
    SELECT n,(n*37)%1024,CONVERT(nvarchar(96),CONCAT(N'値-', n, N'-', REPLICATE(N'行',n%80)))
    FROM numbers WHERE n<=32768;

    INSERT dbo.Probe(Id,GroupId,KeyId,SortValue)
    SELECT Id, CASE WHEN Id<=64 THEN 1 WHEN Id<=8192 THEN 2 ELSE 3 END,
        CASE WHEN Id%257=0 THEN NULL WHEN Id<=64 THEN (Id*37)%32768+1
             WHEN Id<=8192 THEN (Id/16)%512+1 ELSE (Id*37)%2048+1 END,
        (Id*53)%32768
    FROM dbo.Dimension;
    INSERT dbo.Membership(Id,KeyId)
    SELECT Id,CASE WHEN Id%31=0 THEN NULL ELSE (Id*13)%1024+1 END
    FROM dbo.Dimension WHERE Id<=2048;
    INSERT dbo.CalibrationFixture VALUES (1);
END;
IF (SELECT COUNT_BIG(*) FROM dbo.Dimension)<>32768
   OR (SELECT COUNT_BIG(*) FROM dbo.Probe)<>32768
   OR (SELECT COUNT_BIG(*) FROM dbo.Membership)<>2048
   OR NOT EXISTS (SELECT 1 FROM dbo.CalibrationFixture WHERE VersionNumber=1)
    THROW 51003, N'比較データの版または件数が一致しません。', 1;
COMMIT;
GO
CREATE OR ALTER VIEW dbo.PrimaryKeyLookup AS
SELECT s.Id AS ScenarioId,p.Id,d.Payload FROM dbo.Scenario s
JOIN dbo.Probe p ON p.Id<=s.Cutoff LEFT JOIN dbo.Dimension d ON p.KeyId=d.Id;
GO
CREATE OR ALTER VIEW dbo.EarlyPredicate AS
SELECT s.Id AS ScenarioId,p.Id,d.Payload FROM dbo.Scenario s
JOIN dbo.Dimension d ON d.Category<s.Cutoff
JOIN dbo.Probe p ON p.KeyId=d.Id;
GO
CREATE OR ALTER VIEW dbo.SmallMembership AS
SELECT p.Id,p.KeyId FROM dbo.Probe p WHERE p.KeyId IN (1,2,3,4);
GO
CREATE OR ALTER VIEW dbo.ExistsMembership AS
SELECT s.Id AS ScenarioId,p.Id,p.KeyId FROM dbo.Scenario s
JOIN dbo.Probe p ON p.Id<=s.Cutoff
WHERE EXISTS (SELECT 1 FROM dbo.Membership m WHERE m.Id<=s.Cutoff AND m.KeyId=p.KeyId);
GO
CREATE OR ALTER VIEW dbo.CorrelatedAggregate AS
SELECT p.GroupId,p.Id,(SELECT COUNT(*) FROM dbo.Membership m WHERE m.KeyId=p.KeyId) AS Matches
FROM dbo.Probe p;
GO
CREATE OR ALTER VIEW dbo.AggregateAndSort AS
SELECT p.GroupId,d.Category,COUNT(*) AS Matches,MAX(p.SortValue) AS MaximumSortValue
FROM dbo.Probe p JOIN dbo.Dimension d ON p.KeyId=d.Id
GROUP BY p.GroupId,d.Category;
GO
CREATE OR ALTER VIEW dbo.RangeAccess AS
SELECT s.Id AS ScenarioId,p.Id,p.SortValue FROM dbo.Scenario s
JOIN dbo.Probe p ON p.GroupId=s.Id AND p.SortValue<s.Cutoff;
GO
CREATE OR ALTER VIEW dbo.GroupedIndexExtrema AS
SELECT GroupId,MIN(SortValue) AS FirstValue,MAX(SortValue) AS LastValue
FROM dbo.Probe GROUP BY GroupId;
GO
CREATE OR ALTER VIEW dbo.OrderedTop AS
SELECT TOP (32) GroupId, Category, Matches, MaximumSortValue FROM dbo.AggregateAndSort
ORDER BY Matches DESC, GroupId, Category;
GO
CREATE OR ALTER VIEW dbo.EarlyPredicateSelective AS
SELECT p.Id,d.Payload FROM dbo.Probe p
JOIN dbo.Dimension d ON p.KeyId=d.Id AND d.Category<64;
GO
CREATE OR ALTER VIEW dbo.EarlyPredicateBoundary AS
SELECT p.Id,d.Payload FROM dbo.Probe p
JOIN dbo.Dimension d ON p.KeyId=d.Id AND d.Category<512;
GO
CREATE OR ALTER VIEW dbo.EarlyPredicateAll AS
SELECT p.Id,d.Payload FROM dbo.Probe p
JOIN dbo.Dimension d ON p.KeyId=d.Id AND d.Category<1024;
GO
CREATE OR ALTER VIEW dbo.PrimaryKeyLookupSmall AS
SELECT p.Id,d.Payload FROM dbo.Probe p LEFT JOIN dbo.Dimension d ON p.KeyId=d.Id
WHERE p.Id<=64;
GO
CREATE OR ALTER VIEW dbo.PrimaryKeyLookupBoundary AS
SELECT p.Id,d.Payload FROM dbo.Probe p LEFT JOIN dbo.Dimension d ON p.KeyId=d.Id
WHERE p.Id<=8192;
GO
CREATE OR ALTER VIEW dbo.PrimaryKeyLookupAll AS
SELECT p.Id,d.Payload FROM dbo.Probe p LEFT JOIN dbo.Dimension d ON p.KeyId=d.Id;
GO
CREATE OR ALTER VIEW dbo.InnerLookupSmall AS
SELECT p.Id,d.Payload FROM dbo.Probe p JOIN dbo.Dimension d ON p.KeyId=d.Id
WHERE p.Id<=64;
GO
CREATE OR ALTER VIEW dbo.InnerLookupBoundary AS
SELECT p.Id,d.Payload FROM dbo.Probe p JOIN dbo.Dimension d ON p.KeyId=d.Id
WHERE p.Id<=8192;
GO
CREATE OR ALTER VIEW dbo.InnerLookupAll AS
SELECT p.Id,d.Payload FROM dbo.Probe p JOIN dbo.Dimension d ON p.KeyId=d.Id;
GO
CREATE OR ALTER VIEW dbo.ExistsMembershipDistinctKeys AS
SELECT s.Id AS ScenarioId,p.Id,p.KeyId FROM dbo.Scenario s
JOIN dbo.Probe p ON p.Id<=s.Cutoff
JOIN (SELECT DISTINCT s1.Id AS ScenarioId,m.KeyId FROM dbo.Scenario s1
      JOIN dbo.Membership m ON m.Id<=s1.Cutoff WHERE m.KeyId IS NOT NULL) keysForScenario
ON keysForScenario.ScenarioId=s.Id AND keysForScenario.KeyId=p.KeyId;
GO
CREATE OR ALTER VIEW dbo.ExistsMembershipByMinimumId AS
SELECT s.Id AS ScenarioId,p.Id,p.KeyId FROM dbo.Scenario s
JOIN dbo.Probe p ON p.Id<=s.Cutoff
JOIN (SELECT KeyId,MIN(Id) AS FirstId FROM dbo.Membership
      WHERE KeyId IS NOT NULL GROUP BY KeyId) firstMember ON firstMember.KeyId=p.KeyId
WHERE firstMember.FirstId<=s.Cutoff;
GO
IF EXISTS (
    SELECT ScenarioId,Id,KeyId,COUNT_BIG(*) FROM dbo.ExistsMembership GROUP BY ScenarioId,Id,KeyId
    EXCEPT
    SELECT ScenarioId,Id,KeyId,COUNT_BIG(*) FROM dbo.ExistsMembershipByMinimumId GROUP BY ScenarioId,Id,KeyId
) OR EXISTS (
    SELECT ScenarioId,Id,KeyId,COUNT_BIG(*) FROM dbo.ExistsMembershipByMinimumId GROUP BY ScenarioId,Id,KeyId
    EXCEPT
    SELECT ScenarioId,Id,KeyId,COUNT_BIG(*) FROM dbo.ExistsMembership GROUP BY ScenarioId,Id,KeyId
)
    THROW 51013, N'相関EXISTSとキー別の最小IDによる判定で値または出現回数が一致しません。', 1;
GO
CREATE OR ALTER VIEW dbo.CorrelatedAggregatePrecomputed AS
SELECT p.GroupId,p.Id,COALESCE(t.Matches,0) AS Matches FROM dbo.Probe p
LEFT JOIN (SELECT KeyId,COUNT(*) AS Matches FROM dbo.Membership
           WHERE KeyId IS NOT NULL GROUP BY KeyId) t
ON t.KeyId=p.KeyId;
GO
IF EXISTS (
    SELECT ScenarioId,Id,KeyId,COUNT_BIG(*) FROM dbo.ExistsMembership GROUP BY ScenarioId,Id,KeyId
    EXCEPT
    SELECT ScenarioId,Id,KeyId,COUNT_BIG(*) FROM dbo.ExistsMembershipDistinctKeys GROUP BY ScenarioId,Id,KeyId
) OR EXISTS (
    SELECT ScenarioId,Id,KeyId,COUNT_BIG(*) FROM dbo.ExistsMembershipDistinctKeys GROUP BY ScenarioId,Id,KeyId
    EXCEPT
    SELECT ScenarioId,Id,KeyId,COUNT_BIG(*) FROM dbo.ExistsMembership GROUP BY ScenarioId,Id,KeyId
)
    THROW 51004, N'存在判定の2方式で値または出現回数が異なります。', 1;
IF EXISTS (
    SELECT GroupId,Id,Matches,COUNT_BIG(*) FROM dbo.CorrelatedAggregate GROUP BY GroupId,Id,Matches
    EXCEPT
    SELECT GroupId,Id,Matches,COUNT_BIG(*) FROM dbo.CorrelatedAggregatePrecomputed GROUP BY GroupId,Id,Matches
) OR EXISTS (
    SELECT GroupId,Id,Matches,COUNT_BIG(*) FROM dbo.CorrelatedAggregatePrecomputed GROUP BY GroupId,Id,Matches
    EXCEPT
    SELECT GroupId,Id,Matches,COUNT_BIG(*) FROM dbo.CorrelatedAggregate GROUP BY GroupId,Id,Matches
)
    THROW 51005, N'相関集約の2方式で値または出現回数が異なります。', 1;
GO
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.ProbeSmall',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ProbeSmall(Id int NOT NULL PRIMARY KEY, KeyId int NULL);
    INSERT dbo.ProbeSmall(Id,KeyId) SELECT Id,KeyId FROM dbo.Probe WHERE Id<=64;
END;
IF OBJECT_ID(N'dbo.ProbeBoundary',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ProbeBoundary(Id int NOT NULL PRIMARY KEY, KeyId int NULL);
    INSERT dbo.ProbeBoundary(Id,KeyId) SELECT Id,KeyId FROM dbo.Probe WHERE Id<=8192;
END;
IF (SELECT COUNT_BIG(*) FROM dbo.ProbeSmall)<>64 OR (SELECT COUNT_BIG(*) FROM dbo.ProbeBoundary)<>8192
    THROW 51006, N'主キー探索用の外側入力の件数が一致しません。', 1;
COMMIT;
GO
CREATE OR ALTER VIEW dbo.InnerPointSmallInput AS
SELECT p.Id,d.Payload FROM dbo.ProbeSmall p JOIN dbo.Dimension d ON p.KeyId=d.Id;
GO
CREATE OR ALTER VIEW dbo.InnerPointBoundaryInput AS
SELECT p.Id,d.Payload FROM dbo.ProbeBoundary p JOIN dbo.Dimension d ON p.KeyId=d.Id;
GO
CREATE OR ALTER VIEW dbo.ExpandedPredicateInput AS
SELECT p.Id,d.Category,detail.Payload FROM dbo.Probe p
JOIN dbo.Dimension d ON p.KeyId=d.Id
JOIN dbo.Dimension detail ON d.Id=detail.Id;
GO
CREATE OR ALTER VIEW dbo.ExpandedPredicateSelective AS
SELECT Id,Payload FROM dbo.ExpandedPredicateInput WHERE Category<64;
GO
CREATE OR ALTER VIEW dbo.ExpandedPredicateBoundary AS
SELECT Id,Payload FROM dbo.ExpandedPredicateInput WHERE Category<512;
GO
CREATE OR ALTER VIEW dbo.ExpandedPredicateAll AS
SELECT Id,Payload FROM dbo.ExpandedPredicateInput WHERE Category<1024;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.Dimension32',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Dimension32 (Id int NOT NULL PRIMARY KEY, Category int NOT NULL, Payload nvarchar(96) NOT NULL);
    INSERT dbo.Dimension32(Id,Category,Payload) SELECT Id,Category,Payload FROM dbo.Dimension WHERE Id<=32;
END;
IF OBJECT_ID(N'dbo.Dimension1024',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Dimension1024 (Id int NOT NULL PRIMARY KEY, Category int NOT NULL, Payload nvarchar(96) NOT NULL);
    INSERT dbo.Dimension1024(Id,Category,Payload) SELECT Id,Category,Payload FROM dbo.Dimension WHERE Id<=1024;
END;
IF OBJECT_ID(N'dbo.ProbeFixedKeyDomain',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ProbeFixedKeyDomain (Id int NOT NULL PRIMARY KEY, KeyId int NULL);
    INSERT dbo.ProbeFixedKeyDomain(Id,KeyId)
    SELECT Id,CASE WHEN Id%257=0 THEN NULL ELSE (Id*13)%32+1 END FROM dbo.Probe WHERE Id<=8192;
END;
IF (SELECT COUNT_BIG(*) FROM dbo.Dimension32)<>32
   OR (SELECT COUNT_BIG(*) FROM dbo.Dimension1024)<>1024
   OR (SELECT COUNT_BIG(*) FROM dbo.ProbeFixedKeyDomain)<>8192
    THROW 51007, N'右側規模比較の入力件数が一致しません。', 1;
COMMIT;
GO
CREATE OR ALTER VIEW dbo.InnerLookupRight32 AS
SELECT p.Id,d.Payload FROM dbo.ProbeFixedKeyDomain p JOIN dbo.Dimension32 d ON p.KeyId=d.Id;
GO
CREATE OR ALTER VIEW dbo.InnerLookupRight1024 AS
SELECT p.Id,d.Payload FROM dbo.ProbeFixedKeyDomain p JOIN dbo.Dimension1024 d ON p.KeyId=d.Id;
GO
CREATE OR ALTER VIEW dbo.InnerLookupRight32768 AS
SELECT p.Id,d.Payload FROM dbo.ProbeFixedKeyDomain p JOIN dbo.Dimension d ON p.KeyId=d.Id;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.HashPlacementDimension',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.HashPlacementDimension (Id int NOT NULL PRIMARY KEY, Payload int NOT NULL);
    INSERT dbo.HashPlacementDimension(Id,Payload) SELECT Id,Category FROM dbo.Dimension;
END;
IF (SELECT COUNT_BIG(*) FROM dbo.HashPlacementDimension)<>32768
    THROW 51008, N'結合ハッシュ索引の固定幅入力の件数が一致しません。', 1;
COMMIT;
GO
CREATE OR ALTER VIEW dbo.HashPlacementSparseProbes AS
SELECT p.Id,d.Payload FROM dbo.ProbeSmall p JOIN dbo.HashPlacementDimension d ON p.KeyId=d.Id;
GO
CREATE OR ALTER VIEW dbo.HashPlacementRepeatedProbes AS
SELECT p.Id,d.Payload FROM dbo.ProbeFixedKeyDomain p JOIN dbo.HashPlacementDimension d ON p.KeyId=d.Id;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.OuterJoinProbe',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.OuterJoinProbe (Id int NOT NULL PRIMARY KEY, KeyA int NULL, KeyB int NULL);
    INSERT dbo.OuterJoinProbe VALUES (1,1,0),(2,1,0),(3,2,1),(4,2,NULL),
        (5,NULL,0),(6,90000,1),(7,1,99),(8,3,0);
END;
IF OBJECT_ID(N'dbo.CompositeJoinDimension',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CompositeJoinDimension (
        KeyA int NOT NULL, KeyB int NOT NULL, Payload nvarchar(96) NOT NULL,
        PRIMARY KEY (KeyA,KeyB));
    INSERT dbo.CompositeJoinDimension(KeyA,KeyB,Payload)
    SELECT (Id-1)/64+1,(Id-1)%64,Payload FROM dbo.Dimension;
END;
IF (SELECT COUNT_BIG(*) FROM dbo.OuterJoinProbe)<>8
   OR (SELECT COUNT_BIG(*) FROM dbo.CompositeJoinDimension)<>32768
    THROW 51009, N'外部結合と複合主キー比較の入力件数が一致しません。', 1;
COMMIT;
GO
CREATE OR ALTER VIEW dbo.RightOuterPrimaryKey AS
SELECT p.Id AS ProbeId,d.Id AS DimensionId,d.Payload
FROM dbo.Dimension d RIGHT JOIN dbo.OuterJoinProbe p ON d.Id=p.KeyA;
GO
CREATE OR ALTER VIEW dbo.LeftOuterPrimaryKeyMirror AS
SELECT p.Id AS ProbeId,d.Id AS DimensionId,d.Payload
FROM dbo.OuterJoinProbe p LEFT JOIN dbo.Dimension d ON p.KeyA=d.Id;
GO
CREATE OR ALTER VIEW dbo.FullOuterPrimaryKey AS
SELECT p.Id AS ProbeId,d.Id AS DimensionId,d.Payload
FROM dbo.OuterJoinProbe p FULL OUTER JOIN dbo.Dimension32 d ON p.KeyA=d.Id;
GO
CREATE OR ALTER VIEW dbo.FullOuterPrimaryKeyEquivalent AS
SELECT p.Id AS ProbeId,d.Id AS DimensionId,d.Payload
FROM dbo.OuterJoinProbe p LEFT JOIN dbo.Dimension32 d ON p.KeyA=d.Id
UNION ALL
SELECT CAST(NULL AS int),d.Id,d.Payload
FROM dbo.Dimension32 d
WHERE NOT EXISTS (SELECT 1 FROM dbo.OuterJoinProbe p WHERE p.KeyA=d.Id);
GO
CREATE OR ALTER VIEW dbo.CompositePrimaryKeyFull AS
SELECT p.Id AS ProbeId,d.KeyA,d.KeyB,d.Payload
FROM dbo.OuterJoinProbe p LEFT JOIN dbo.CompositeJoinDimension d
    ON p.KeyB=d.KeyB AND p.KeyA=d.KeyA;
GO
CREATE OR ALTER VIEW dbo.CompositePrimaryKeyPrefixOnly AS
SELECT p.Id AS ProbeId,d.KeyA,d.KeyB,d.Payload
FROM dbo.OuterJoinProbe p LEFT JOIN dbo.CompositeJoinDimension d ON p.KeyA=d.KeyA;
GO
IF EXISTS (
    SELECT ProbeId,DimensionId,Payload,COUNT_BIG(*) FROM dbo.RightOuterPrimaryKey GROUP BY ProbeId,DimensionId,Payload
    EXCEPT
    SELECT ProbeId,DimensionId,Payload,COUNT_BIG(*) FROM dbo.LeftOuterPrimaryKeyMirror GROUP BY ProbeId,DimensionId,Payload
)
OR EXISTS (
    SELECT ProbeId,DimensionId,Payload,COUNT_BIG(*) FROM dbo.LeftOuterPrimaryKeyMirror GROUP BY ProbeId,DimensionId,Payload
    EXCEPT
    SELECT ProbeId,DimensionId,Payload,COUNT_BIG(*) FROM dbo.RightOuterPrimaryKey GROUP BY ProbeId,DimensionId,Payload
)
OR (SELECT COUNT_BIG(*) FROM dbo.RightOuterPrimaryKey)<>8
OR (SELECT COUNT_BIG(*) FROM dbo.RightOuterPrimaryKey WHERE DimensionId IS NULL)<>2
    THROW 51010, N'左右外部結合の同値対とNULL拡張が一致しません。', 1;

IF EXISTS (
    SELECT ProbeId,DimensionId,Payload,COUNT_BIG(*) FROM dbo.FullOuterPrimaryKey GROUP BY ProbeId,DimensionId,Payload
    EXCEPT
    SELECT ProbeId,DimensionId,Payload,COUNT_BIG(*) FROM dbo.FullOuterPrimaryKeyEquivalent GROUP BY ProbeId,DimensionId,Payload
)
OR EXISTS (
    SELECT ProbeId,DimensionId,Payload,COUNT_BIG(*) FROM dbo.FullOuterPrimaryKeyEquivalent GROUP BY ProbeId,DimensionId,Payload
    EXCEPT
    SELECT ProbeId,DimensionId,Payload,COUNT_BIG(*) FROM dbo.FullOuterPrimaryKey GROUP BY ProbeId,DimensionId,Payload
)
OR (SELECT COUNT_BIG(*) FROM dbo.FullOuterPrimaryKey)<>37
   OR (SELECT COUNT_BIG(*) FROM dbo.FullOuterPrimaryKey WHERE ProbeId IS NULL)<>29
   OR (SELECT COUNT_BIG(*) FROM dbo.FullOuterPrimaryKey WHERE DimensionId IS NULL)<>2
    THROW 51011, N'完全外部結合の同値対または両側の未一致件数が一致しません。', 1;

IF (SELECT COUNT_BIG(*) FROM dbo.CompositePrimaryKeyFull)<>8
   OR (SELECT COUNT_BIG(*) FROM dbo.CompositePrimaryKeyFull WHERE KeyA IS NULL)<>4
   OR (SELECT COUNT_BIG(*) FROM dbo.CompositePrimaryKeyPrefixOnly)<>386
    THROW 51012, N'複合主キーの全成分・先頭成分の一致件数が一致しません。', 1;
GO
