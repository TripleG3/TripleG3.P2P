-- Apply once, in a deployment-owned migration, to the application's database.
-- Never delete lease rows or reset Epoch, including during schema migrations.
CREATE SCHEMA p2p;
GO
CREATE TABLE p2p.HostLease (
    HubId uniqueidentifier NOT NULL CONSTRAINT PK_P2P_HostLease PRIMARY KEY,
    Epoch bigint NOT NULL CONSTRAINT CK_P2P_HostLease_Epoch CHECK (Epoch > 0),
    DeviceId uniqueidentifier NULL,
    CredentialHash binary(32) NULL,
    ExpiresUtc datetime2(7) NULL,
    CONSTRAINT CK_P2P_HostLease_Owner CHECK (
        (DeviceId IS NULL AND CredentialHash IS NULL AND ExpiresUtc IS NULL) OR
        (DeviceId IS NOT NULL AND CredentialHash IS NOT NULL AND ExpiresUtc IS NOT NULL))
);
