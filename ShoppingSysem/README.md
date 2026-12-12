# ShoppingSystem

Multi-shop shopping system built with Blazor (.NET 10), ASP.NET Core Identity and EF Core (SQL Server).

## Requirements

- .NET 10 SDK
- SQL Server or LocalDB
- `dotnet-ef` tool: `dotnet tool install --global dotnet-ef`

## Setup

```bash
dotnet restore
dotnet ef database update
dotnet run
```

The app does not apply migrations on startup. Run `dotnet ef database update` after every pull that adds a migration.

## Configuration

Set in `appsettings.json`, user secrets or environment variables. Keep passwords out of source control:

```bash
dotnet user-secrets set "AdminProvisioning:Password" "<password>"
```

| Key | Purpose |
|---|---|
| `ConnectionStrings:DefaultConnection` | SQL Server connection string |
| `Smtp:*` | Outgoing email (Host, Port, Username, Password, FromAddress, FromName, EnableSsl) |
| `DevelopmentEmail:OutputDirectory` | Folder where emails are written in Development (default `DevEmails`) |
| `AdminProvisioning:Enabled/Email/Password` | Creates the first Admin account at startup. Turn off after first run |
| `ForwardedHeaders:*` | Trusted proxies and networks. Headers are trusted only when these lists are not empty |

## Roles

| Role | Access |
|---|---|
| Admin | Manage shops, shopkeepers and items; approve products |
| Shopkeeper | Manage own products, make sales, view sales history and customer orders |
| Customer | Browse shop, place orders, view own orders |

## Tests

```bash
dotnet test
```
