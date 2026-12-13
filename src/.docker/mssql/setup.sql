USE master
GO

IF DB_ID('OpenWorldServer') IS NULL
BEGIN
    RESTORE DATABASE OpenWorldServer
    FROM DISK =  N'/user/config/backups/OpenWorldServerEmpty.bak' WITH REPLACE,
        MOVE N'OpenWorldServer' TO N'/var/opt/mssql/data/OpenWorldServer.mdf',
        MOVE N'OpenWorldServer_log' TO  N'/var/opt/mssql/data/OpenWorldServer_log.ldf',
    NOUNLOAD,
    STATS = 5;
END
GO

USE OpenWorldServer
GO

IF OBJECT_ID('dbo.EdgeServers', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.EdgeServers
    (
        EdgeServerID INT IDENTITY(1,1) CONSTRAINT PK_EdgeServers PRIMARY KEY,
        CustomerGUID UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Customers (CustomerGUID),
        Host VARCHAR(253) NOT NULL,
        Port INT NOT NULL CHECK (Port BETWEEN 1 AND 65535),
        IsActive BIT NOT NULL DEFAULT 0,
        ServerCredentialHash VARCHAR(64) NULL,
        UpdatedAtUtc DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT UQ_EdgeServers_Endpoint UNIQUE (CustomerGUID, Host, Port)
    );
END;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('WorldServers', 'LauncherRunId') IS NULL
    ALTER TABLE WorldServers ADD LauncherRunId UNIQUEIDENTIFIER NULL;
IF COL_LENGTH('WorldServers', 'LauncherLeaseUntilUtc') IS NULL
    ALTER TABLE WorldServers ADD LauncherLeaseUntilUtc DATETIME2 NULL;
IF COL_LENGTH('MapInstances', 'IsMinimumInstance') IS NULL
    ALTER TABLE MapInstances ADD IsMinimumInstance INT NOT NULL DEFAULT 0;
IF COL_LENGTH('MapInstances', 'EdgeServerID') IS NULL
    ALTER TABLE MapInstances ADD EdgeServerID INT NULL;
IF OBJECT_ID('LauncherZoneTargets', 'U') IS NULL
    CREATE TABLE LauncherZoneTargets (
        CustomerGUID UNIQUEIDENTIFIER NOT NULL,
        WorldServerID INT NOT NULL,
        MapID INT NOT NULL,
        ServerType INT NOT NULL,
        PRIMARY KEY (CustomerGUID, WorldServerID, MapID)
    );
IF OBJECT_ID('ZoneJoinReservations', 'U') IS NULL
BEGIN
    CREATE TABLE ZoneJoinReservations (
        CustomerGUID UNIQUEIDENTIFIER NOT NULL,
        CharacterID INT NOT NULL,
        MapInstanceID INT NOT NULL,
        ExpiresAtUtc DATETIME2 NOT NULL,
        Claimed INT NOT NULL DEFAULT 0,
        PRIMARY KEY (CustomerGUID, CharacterID)
    );
    CREATE INDEX IX_ZoneJoinReservations_Instance ON ZoneJoinReservations (CustomerGUID, MapInstanceID, ExpiresAtUtc);
END;
COMMIT TRANSACTION;
