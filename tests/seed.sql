IF DB_ID('DbSyncTest_Source') IS NOT NULL BEGIN ALTER DATABASE DbSyncTest_Source SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE DbSyncTest_Source; END
IF DB_ID('DbSyncTest_Target') IS NOT NULL BEGIN ALTER DATABASE DbSyncTest_Target SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE DbSyncTest_Target; END
IF DB_ID('DbSyncTest_Fresh') IS NOT NULL BEGIN ALTER DATABASE DbSyncTest_Fresh SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE DbSyncTest_Fresh; END
GO
CREATE DATABASE DbSyncTest_Source;
CREATE DATABASE DbSyncTest_Target;
CREATE DATABASE DbSyncTest_Fresh;   -- stays empty until the "fresh database" tests deploy into it
GO
USE DbSyncTest_Source;
GO
CREATE SCHEMA Gateway;
GO
CREATE TYPE dbo.Phone FROM varchar(20) NOT NULL;
GO
CREATE TYPE dbo.IdList AS TABLE (Id int NOT NULL PRIMARY KEY, Note nvarchar(50) NULL);
GO
CREATE SEQUENCE dbo.CaseNumber AS bigint START WITH 1000 INCREMENT BY 1;
GO
CREATE TABLE dbo.Customer (
    CustomerID int IDENTITY(1,1) PRIMARY KEY,
    Name nvarchar(200) NOT NULL,
    Code varchar(20) COLLATE Latin1_General_CS_AS NOT NULL CONSTRAINT UQ_Customer_Code UNIQUE,
    Phone dbo.Phone NULL,
    CreatedOn datetime NOT NULL DEFAULT (getdate()),
    IsActive bit NOT NULL CONSTRAINT DF_Customer_IsActive DEFAULT ((1)),
    Balance decimal(18,2) NULL,
    Rate float NULL,
    Doc varbinary(max) NULL,
    RowId uniqueidentifier ROWGUIDCOL NOT NULL DEFAULT (newid()),
    DisplayName AS (Name + N' #' + CAST(CustomerID AS nvarchar(10))),
    CONSTRAINT CK_Customer_Balance CHECK (Balance >= 0)
);
CREATE TABLE dbo.[Case] (
    CaseID int IDENTITY(1,1) NOT NULL,
    CustomerID int NOT NULL,
    Status varchar(20) NOT NULL,
    Ref nvarchar(50) NULL,
    OpenedOn datetime2(3) NOT NULL,
    CONSTRAINT PK_Case PRIMARY KEY CLUSTERED (CaseID),
    CONSTRAINT FK_Case_Customer FOREIGN KEY (CustomerID) REFERENCES dbo.Customer (CustomerID) ON DELETE CASCADE,
    CHECK (Status IN ('Open','Closed'))
);
CREATE INDEX IX_Case_Status ON dbo.[Case] (Status, OpenedOn DESC) INCLUDE (Ref) WHERE Ref IS NOT NULL;
CREATE TABLE Gateway.Route (RouteID int NOT NULL PRIMARY KEY, Path nvarchar(400) NOT NULL, CaseID int NULL REFERENCES dbo.[Case](CaseID));
CREATE TABLE dbo.DropdownValues (Id int IDENTITY(1,1) PRIMARY KEY, CategoryType varchar(50) NOT NULL, Code varchar(50) NOT NULL, Label nvarchar(200) NULL, CreatedOn datetime NOT NULL DEFAULT getdate());
SET IDENTITY_INSERT dbo.DropdownValues ON;
INSERT dbo.DropdownValues (Id, CategoryType, Code, Label, CreatedOn) VALUES (1, 'Status', 'Open', N'Open ''case''', '2026-01-01T10:00:00.123'), (2, 'Status', 'Closed', NULL, '2026-01-02'), (3, 'Lang', 'ur', N'اردو', '2026-01-03');
SET IDENTITY_INSERT dbo.DropdownValues OFF;
GO
CREATE SYNONYM dbo.Routes FOR Gateway.Route;
GO
-- comment mentioning create procedure dbo.Wrong in a header
CREATE FUNCTION dbo.fn_Prefix (@s nvarchar(50)) RETURNS nvarchar(60) AS BEGIN RETURN N'C-' + @s; END
GO
CREATE VIEW dbo.vwCaseBase AS SELECT c.CaseID, c.Status, dbo.fn_Prefix(c.Ref) AS PrefRef FROM dbo.[Case] c;
GO
CREATE VIEW dbo.vwOpenCases AS SELECT CaseID, PrefRef FROM dbo.vwCaseBase WHERE Status = 'Open';
GO
CREATE VIEW dbo.vwCustomerCount WITH SCHEMABINDING AS SELECT c.CustomerID, COUNT_BIG(*) AS Cnt FROM dbo.[Case] c GROUP BY c.CustomerID;
GO
CREATE UNIQUE CLUSTERED INDEX IXV_CustomerCount ON dbo.vwCustomerCount (CustomerID);
GO
CREATE PROCEDURE GetCases @ids dbo.IdList READONLY AS
BEGIN
    SELECT v.* FROM dbo.vwOpenCases v JOIN @ids i ON i.Id = v.CaseID;
END
GO
CREATE PROC dbo.OldName AS SELECT 1 AS x;
GO
EXEC sp_rename 'dbo.OldName', 'NewName';
GO
SET QUOTED_IDENTIFIER OFF;
GO
CREATE PROCEDURE dbo.LegacyQuoted AS SELECT "double quoted string" AS s;
GO
SET QUOTED_IDENTIFIER ON;
GO
CREATE TRIGGER dbo.trg_Case_Audit ON dbo.[Case] AFTER UPDATE AS SET NOCOUNT ON;
GO
DISABLE TRIGGER dbo.trg_Case_Audit ON dbo.[Case];
GO
CREATE TRIGGER DDLAudit ON DATABASE FOR CREATE_PROCEDURE AS SET NOCOUNT ON;
GO
CREATE PROCEDURE dbo.Cleanup_temp AS SELECT 1;
GO

