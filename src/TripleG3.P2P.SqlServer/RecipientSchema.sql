-- Apply once after LeaseSchema.sql; upgrades from 1.2.56 and 1.2.57 preserve their existing migrations.
CREATE TABLE p2p.ReliableRecipientReceipt (
    HubId uniqueidentifier NOT NULL,
    DeliveryId uniqueidentifier NOT NULL,
    RecipientDeviceId uniqueidentifier NOT NULL,
    OriginEpoch bigint NOT NULL,
    SenderDeviceId uniqueidentifier NOT NULL,
    Contract nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Sha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CONSTRAINT PK_P2P_ReliableRecipientReceipt PRIMARY KEY (HubId, DeliveryId, RecipientDeviceId),
    CONSTRAINT CK_P2P_ReliableRecipientReceipt_Epoch CHECK (OriginEpoch > 0)
);
