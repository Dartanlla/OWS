BEGIN;
ALTER TABLE WorldServers ADD COLUMN IF NOT EXISTS LauncherRunId UUID;
ALTER TABLE WorldServers ADD COLUMN IF NOT EXISTS LauncherLeaseUntilUtc TIMESTAMP WITH TIME ZONE;
ALTER TABLE MapInstances ADD COLUMN IF NOT EXISTS IsMinimumInstance INT NOT NULL DEFAULT 0;
ALTER TABLE MapInstances ADD COLUMN IF NOT EXISTS EdgeServerID INT;
CREATE TABLE IF NOT EXISTS LauncherZoneTargets (
    CustomerGUID UUID NOT NULL,
    WorldServerID INT NOT NULL,
    MapID INT NOT NULL,
    ServerType INT NOT NULL,
    PRIMARY KEY (CustomerGUID, WorldServerID, MapID)
);
CREATE TABLE IF NOT EXISTS ZoneJoinReservations (
    CustomerGUID UUID NOT NULL,
    CharacterID INT NOT NULL,
    MapInstanceID INT NOT NULL,
    ExpiresAtUtc TIMESTAMP WITH TIME ZONE NOT NULL,
    Claimed INT NOT NULL DEFAULT 0,
    PRIMARY KEY (CustomerGUID, CharacterID)
);
CREATE INDEX IF NOT EXISTS IX_ZoneJoinReservations_Instance ON ZoneJoinReservations (CustomerGUID, MapInstanceID, ExpiresAtUtc);
COMMIT;
