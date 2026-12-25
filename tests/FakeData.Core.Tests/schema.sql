CREATE SCHEMA Sales;
GO
CREATE TYPE dbo.Money2 FROM decimal(12,2) NOT NULL;
CREATE SEQUENCE dbo.Seq START WITH 1;
GO
CREATE TABLE dbo.Country (Code char(2) PRIMARY KEY, Name nvarchar(60) NOT NULL UNIQUE);
CREATE TABLE Sales.Customer (
  CustomerId int IDENTITY PRIMARY KEY, FirstName nvarchar(50) NOT NULL, LastName nvarchar(50) NOT NULL,
  FullName AS (FirstName + N' ' + LastName), Email varchar(80) NOT NULL UNIQUE, Phone varchar(20) NULL,
  CountryCode char(2) NOT NULL REFERENCES dbo.Country(Code), BirthDate date NULL,
  Status varchar(10) NOT NULL DEFAULT 'New' CHECK (Status IN ('New','Active','Closed')),
  CreditLimit dbo.Money2, Rating tinyint NULL CHECK (Rating BETWEEN 1 AND 5),
  RowGuid uniqueidentifier NOT NULL DEFAULT newid(), Ver rowversion,
  CONSTRAINT CK_Birth CHECK (BirthDate >= '1930-01-01' AND BirthDate <= dateadd(year,-18,getdate())));
CREATE TABLE Sales.CustomerProfile (
  CustomerId int PRIMARY KEY REFERENCES Sales.Customer(CustomerId) ON DELETE CASCADE, Bio nvarchar(max) NULL, Settings xml NULL);
CREATE TABLE dbo.[Weird ]]Name's] (Id int PRIMARY KEY, [Select] nvarchar(20) NOT NULL, [a.b] int NOT NULL);
CREATE TABLE dbo.Product (
  ProductId int NOT NULL PRIMARY KEY, Sku char(8) NOT NULL UNIQUE CHECK (Sku LIKE '[A-Z][A-Z][A-Z]-[0-9][0-9][0-9][0-9]'),
  Name nvarchar(100) NOT NULL, Price money NOT NULL CHECK (Price > 0), Weight decimal(8,3) NULL, Discount decimal(3,2) NOT NULL CHECK (Discount >= 0 AND Discount < 1),
  Code varchar(5) NOT NULL CHECK (len(Code) = 5), SellStart datetime NOT NULL, SellEnd datetime NULL,
  CONSTRAINT CK_Sell CHECK (SellEnd >= SellStart OR SellEnd IS NULL));
CREATE TABLE Sales.[Order] (
  OrderId bigint IDENTITY(1000,5) PRIMARY KEY, CustomerId int NOT NULL REFERENCES Sales.Customer(CustomerId),
  OrderDate datetime2(3) NOT NULL DEFAULT sysdatetime(), ShippedDate datetimeoffset NULL, Num int NOT NULL DEFAULT (NEXT VALUE FOR dbo.Seq));
CREATE TABLE Sales.OrderLine (
  OrderId bigint NOT NULL REFERENCES Sales.[Order](OrderId), LineNumber smallint NOT NULL,
  ProductId int NOT NULL REFERENCES dbo.Product(ProductId), Quantity int NOT NULL CHECK (Quantity > 0), PRIMARY KEY (OrderId, LineNumber));
CREATE TABLE dbo.Tag (TagId tinyint IDENTITY PRIMARY KEY, Name varchar(3) NOT NULL UNIQUE);
CREATE TABLE dbo.ProductTag (ProductId int NOT NULL REFERENCES dbo.Product(ProductId), TagId tinyint NOT NULL REFERENCES dbo.Tag(TagId), PRIMARY KEY (ProductId, TagId));
CREATE TABLE dbo.Employee (EmployeeId int IDENTITY PRIMARY KEY, Name nvarchar(60) NOT NULL, ManagerId int NULL REFERENCES dbo.Employee(EmployeeId));
CREATE TABLE dbo.SelfRequired (Id uniqueidentifier PRIMARY KEY, RootId uniqueidentifier NOT NULL REFERENCES dbo.SelfRequired(Id));
CREATE TABLE dbo.Dept (DeptId int IDENTITY PRIMARY KEY, Name varchar(30) NOT NULL, HeadId int NULL);
CREATE TABLE dbo.Staff (StaffId int IDENTITY PRIMARY KEY, DeptId int NOT NULL REFERENCES dbo.Dept(DeptId));
ALTER TABLE dbo.Dept ADD CONSTRAINT FK_Head FOREIGN KEY (HeadId) REFERENCES dbo.Staff(StaffId);
CREATE TABLE dbo.Tenant (TenantId int PRIMARY KEY, Name varchar(30));
CREATE TABLE dbo.Project (TenantId int NOT NULL REFERENCES dbo.Tenant, ProjectId int NOT NULL, PRIMARY KEY (TenantId, ProjectId));
CREATE TABLE dbo.Member (TenantId int NOT NULL REFERENCES dbo.Tenant, MemberId int NOT NULL, PRIMARY KEY (TenantId, MemberId));
CREATE TABLE dbo.Assignment (AssignmentId int IDENTITY PRIMARY KEY, TenantId int NOT NULL, ProjectId int NOT NULL, MemberId int NULL,
  FOREIGN KEY (TenantId, ProjectId) REFERENCES dbo.Project, FOREIGN KEY (TenantId, MemberId) REFERENCES dbo.Member);
CREATE TABLE dbo.AllTypes (
  a tinyint, b smallint, c int, d bigint, e decimal(38,10), f numeric(5,5), g money, h smallmoney, i float, j real, k bit,
  l char(5), m varchar(max), n nchar(5), o nvarchar(max), p text, q ntext, r date, s datetime, t smalldatetime, u datetime2(0), v datetimeoffset(2), w time(1),
  x binary(4), y varbinary(max), z image, aa uniqueidentifier, ab xml, ac sql_variant, ad hierarchyid, ae geography, af sysname NULL, ag int SPARSE NULL);
CREATE TABLE dbo.OnlyDefaults (Id int IDENTITY PRIMARY KEY);
CREATE TABLE dbo.Hist (Id int IDENTITY PRIMARY KEY, Name varchar(20) NOT NULL,
  F datetime2 GENERATED ALWAYS AS ROW START HIDDEN, T datetime2 GENERATED ALWAYS AS ROW END HIDDEN, PERIOD FOR SYSTEM_TIME (F,T))
  WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.HistOld));
CREATE TABLE dbo.Complex (Id int IDENTITY PRIMARY KEY, A int NOT NULL, B int NOT NULL, CONSTRAINT CK_Complex CHECK (A + B > 0));
CREATE TABLE dbo.Branches (Id int IDENTITY PRIMARY KEY, P int NULL REFERENCES dbo.Tenant, L int NOT NULL, Q decimal(8,2) NOT NULL, Shelf nvarchar(10) NOT NULL,
  CONSTRAINT CK_Lvl CHECK (P IS NULL AND L = 0 AND Q = 1 OR P IS NOT NULL AND L >= 1), CONSTRAINT CK_Shelf CHECK (Shelf LIKE '[A-Za-z]' OR Shelf = 'N/A'));
CREATE TABLE dbo.Pair (Id int IDENTITY PRIMARY KEY, A int NOT NULL REFERENCES dbo.Tenant, B int NOT NULL REFERENCES dbo.Tenant, CONSTRAINT CK_Pair CHECK (A <> B));
CREATE TABLE dbo.Impossible (Id int IDENTITY PRIMARY KEY, A int NOT NULL, CONSTRAINT CK_Imp CHECK (A > 5 AND A < 3));
CREATE TABLE dbo.Filtered (Id int IDENTITY PRIMARY KEY, Ext varchar(20) NULL);
CREATE UNIQUE INDEX UX_Ext ON dbo.Filtered(Ext) WHERE Ext IS NOT NULL;
CREATE TABLE dbo.DefaultNull (Id int IDENTITY PRIMARY KEY, X varchar(20) NULL DEFAULT 'dflt', Y varchar(20) NULL DEFAULT 'dflt');
