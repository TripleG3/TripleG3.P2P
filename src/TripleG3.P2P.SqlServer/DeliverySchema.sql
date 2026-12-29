-- Apply once after LeaseSchema.sql, including when upgrading an existing 1.2.56 database.
CREATE TABLE p2p.ReliableDelivery (
    HubId uniqueidentifier NOT NULL,
    DeliveryId uniqueidentifier NOT NULL,
    RecipientDeviceId uniqueidentifier NOT NULL,
    OriginEpoch bigint NOT NULL,
    SenderDeviceId uniqueidentifier NOT NULL,
    Contract nvarchar(128) NOT NULL,
    Sha256 char(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    Payload varbinary(2048) NOT NULL,
    Acknowledged bit NOT NULL,
    CONSTRAINT PK_P2P_ReliableDelivery PRIMARY KEY (HubId, DeliveryId, RecipientDeviceId),
    CONSTRAINT CK_P2P_ReliableDelivery_Epoch CHECK (OriginEpoch > 0),
    CONSTRAINT CK_P2P_ReliableDelivery_Payload CHECK (DATALENGTH(Payload) BETWEEN 1 AND 2048)
);
