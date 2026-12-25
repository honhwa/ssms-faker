# SSMS Fake Data Generator

An extension for SQL Server Management Studio 22. Right-click a table in Object Explorer, choose
**Generate Fake Data...**, and fill it with realistic rows made by [Bogus](https://github.com/bchavez/Bogus),
the C# port of Faker.

## Install

1. Download the `.vsix` from the [latest release](https://github.com/rer145/ssms-faker/releases/latest) and close SSMS.
2. On the Windows machine that runs SSMS, double-click the `.vsix` and confirm.
3. Start SSMS, expand a database's **Tables**, and right-click a table.

To uninstall, use SSMS's extension manager, or run this with SSMS closed:

```powershell
& "C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\VSIXInstaller.exe" /uninstall:SsmsFakeData.7d0e6f0b-3c52-4d0e-9a4e-52b7a1c98f31
```

If the menu item is missing, start SSMS once with `SSMS.exe /log`, then search
`%AppData%\Microsoft\SSMS\22.0_*\ActivityLog.xml` for "Fake Data".

## What the options do

| Option | Effect |
| --- | --- |
| Rows to add | Rows for the selected table. Other tables can be changed one by one on the **Tables** tab. |
| Related tables | Also fills parent tables, child tables, or both. An empty table that a required foreign key points to is always added. |
| Delete existing rows first | Uses TRUNCATE where SQL Server allows it and DELETE elsewhere, and restarts identity numbering. Child tables whose rows point to the table are cleared too. You see the list and confirm it first. |
| Language | The Bogus locale for names, addresses and so on. |
| Seed | The same seed gives the same random choices. Dates are relative to today. |
| Fire insert triggers | Off by default. |
| Columns tab | The generator, its options and the share of NULLs for each column. Generators are guessed from names, types and CHECK rules. |
| Preview tab | Sample rows. Nothing is written. |

Everything runs in one transaction. If a run fails or you cancel it, nothing changes, deletes included.
That also means the tables stay locked until the run ends.

Generated emails use `example.com`, and phone numbers use the reserved 555-01xx range where the column has room.

## Limits

- SQL Server 2016 or later, or Azure SQL Database.
- `hierarchyid`, `geography`, `geometry`, `vector`, Always Encrypted columns and XML with a schema get NULL or
  their default. A table that requires a value in such a column can't be filled.
- CHECK rules that use functions or arithmetic the tool can't read cause a warning, and rows may then be rejected.
- Foreign keys draw from up to 100,000 parent rows.
- SSMS has no supported way to extend this menu. A future SSMS update can break the menu item.

## Build

Needs the .NET 8 SDK or later, on Windows, macOS or Linux. SSMS and Visual Studio are not needed.

```
dotnet run --project tools/PackVsix        # writes dist/SsmsFakeData-<version>.vsix
dotnet test tests/FakeData.Core.Tests      # needs a SQL Server it may create databases on
```

The tests use `localhost` with the `sa` password `Test_1234!`. Set `FAKEDATA_TEST_SQL` to a connection string to use another server:

```
docker run -d -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD='Test_1234!' -p 1433:1433 mcr.microsoft.com/mssql/server:2022-latest
```

GitHub Actions runs both on every pull request and every push to `master`. The `.vsix` is attached to the run as `vsix`.

## Release

On GitHub, open **Actions > Release > Run workflow** and enter a version such as `1.2.3`. It must be higher than the
last release, because SSMS won't install a version it already has. The workflow builds and tests, commits the version to
`master`, and publishes a release tagged `v1.2.3` with the `.vsix` attached.

## Source folders

| Folder | Contents |
| --- | --- |
| `src/FakeData.Core` | Schema reading, planning, generators, inserts. No SSMS or UI code. |
| `src/FakeData.UI` | The dialog (WinForms). |
| `src/SsmsFakeData` | The SSMS package: menu item and connection. |
| `tools/PackVsix` | Builds and packs the `.vsix`. |
