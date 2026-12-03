SET NOCOUNT ON;
DECLARE @file nvarchar(260);
SELECT @file=physical_name
FROM sys.master_files
WHERE database_id=DB_ID(N'AdventureWorks2025') AND file_id=1 AND type=0;

DECLARE @directory nvarchar(260);
IF @expectedLinuxDirectory IS NOT NULL
BEGIN
    IF LEFT(@file,1)=N'/' AND CHARINDEX(N'/',REVERSE(@file))>0
        SET @directory=LEFT(@file,LEN(@file)-CHARINDEX(N'/',REVERSE(@file)));

    IF @directory IS NULL OR @directory COLLATE Latin1_General_100_BIN2<>@expectedLinuxDirectory COLLATE Latin1_General_100_BIN2
       OR NOT EXISTS(SELECT 1 FROM sys.dm_os_file_exists(@directory) WHERE file_is_a_directory=1)
        THROW 51000,N'AdventureWorks2025 のデータフォルダーが明示指定の Linux 保存先と一致しません。検証用 DB は作成しません。',1;
END
ELSE
BEGIN
    IF LEFT(@file,3)=N'G:\' AND CHARINDEX(N'\',REVERSE(@file))>0
    SET @directory=LEFT(@file,LEN(@file)-CHARINDEX(N'\',REVERSE(@file)));

    IF @directory IS NULL OR NOT EXISTS(
        SELECT 1 FROM sys.dm_os_file_exists(@directory) WHERE file_is_a_directory=1
    )
        THROW 51000,N'AdventureWorks2025 の G ドライブ上のデータフォルダーを SQL Server から確認できません。検証用 DB は作成しません。',1;
END

SELECT @directory;
