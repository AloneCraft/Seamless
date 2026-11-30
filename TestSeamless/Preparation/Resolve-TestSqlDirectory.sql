SET NOCOUNT ON;
DECLARE @file nvarchar(260);
SELECT @file=physical_name
FROM sys.master_files
WHERE database_id=DB_ID(N'AdventureWorks2025') AND file_id=1 AND type=0;

DECLARE @directory nvarchar(260);
IF LEFT(@file,3)=N'G:\' AND CHARINDEX(N'\',REVERSE(@file))>0
    SET @directory=LEFT(@file,LEN(@file)-CHARINDEX(N'\',REVERSE(@file)));

IF @directory IS NULL OR NOT EXISTS(
    SELECT 1 FROM sys.dm_os_file_exists(@directory) WHERE file_is_a_directory=1
)
    THROW 51000,N'AdventureWorks2025 の G ドライブ上のデータフォルダーを SQL Server から確認できません。検証用 DB は作成しません。',1;

SELECT @directory;
