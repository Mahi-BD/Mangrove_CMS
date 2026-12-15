# 🌿 Mangrove CMS

**A WordPress-style content management system built with ASP.NET Core and SQLite.**
It's a single, self-contained app: no database server to install, no Node build step, and no CDN dependencies.

[![build](https://github.com/Mahi-BD/Mangrove_CMS/actions/workflows/build.yml/badge.svg)](https://github.com/Mahi-BD/Mangrove_CMS/actions/workflows/build.yml)
![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)
![SQLite](https://img.shields.io/badge/database-SQLite-003B57)
![License: MIT](https://img.shields.io/badge/license-MIT-green)

## Features

| | |
|---|---|
| **Posts & pages** | Drafts, publishing, scheduled posts, sticky posts, trash and restore, nested pages, featured images, excerpts and SEO meta descriptions |
| **Page types** | *Standard* pages with text and images; *table pages* (officer lists, directories, price lists) with typed columns (serial no., text, number, phone, email, image, link, date), spreadsheet-style editing, drag-to-resize columns, Excel/CSV import, and paging or a single long page; *notice boards* with dated notices, multiple attached files per notice, and a details page for each |
| **Writing** | Markdown editor with a toolbar, live preview, keyboard shortcuts, and paste or drag-and-drop image upload |
| **Taxonomies** | Categories (hierarchical) and tags, each with an archive page |
| **Media library** | Upload, search, alt text and captions. File types are allow-listed, and SVG/HTML uploads are blocked |
| **Comments** | Threaded replies, a moderation queue (approve, spam, trash), a honeypot and rate limiting |
| **Many websites** | One installation runs any number of websites. Each has its own domain(s), theme, users, uploads and **its own SQLite file**. A super admin panel creates, suspends and removes them |
| **Users & roles** | Administrator, Editor, Author, Subscriber. Optional public registration |
| **Themes** | Razor themes with fallback: a theme overrides only the views it needs. Ships with *Mangrove* (magazine layout, Literata) and *Minimal* (single column) |
| **Menus** | WordPress-style menu builder for the main and footer menus: add pages, posts, categories, tags or custom links, drag to reorder and drop into another item to nest (SortableJS, three levels, shown as dropdowns), keyboard move buttons; links follow pages when their address changes |
| **SEO** | Clean `/slug` URLs (Unicode-friendly, e.g. Bangla), RSS feed (`/feed`), `sitemap.xml`, `robots.txt`, canonical and Open Graph tags |
| **Security** | PBKDF2 password hashing, JWT (HS256) session cookie (HttpOnly), antiforgery on every POST, sanitized HTML output, login rate limiting, and sessions revoked on password or role change |
| **Logs** | *Activity* log (sign-ins, failed sign-ins, rate-limit blocks, user/role changes, publishing, deletes, uploads, settings) with filters and CSV export, and a *System* log viewer for the daily rolling log files (super admins only) |
| **Setup** | First-run wizard creates the admin account and optional sample content |

## Design

The admin and both themes use self-hosted open-source fonts ([Literata](https://github.com/googlefonts/literata) for reading, [Schibsted Grotesk](https://github.com/schibsted/schibsted-grotesk) for the interface; SIL OFL 1.1, in `wwwroot/fonts`). The palette comes from the mangrove forest: tidewater green, brackish teal and tannin amber. Light and dark mode follow the visitor's system setting.

## Quick start

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
git clone https://github.com/Mahi-BD/Mangrove_CMS.git
cd Mangrove_CMS
dotnet run --project src/Mangrove.Cms
```

Open **http://localhost:5080**. The setup wizard asks for a site title and an administrator account.
The admin dashboard lives at **/admin**.

### Docker

```bash
docker build -t mangrove-cms .
docker run -d -p 8080:8080 -v mangrove-data:/data -v mangrove-uploads:/app/wwwroot/uploads mangrove-cms
```

## Deploying

```bash
dotnet publish src/Mangrove.Cms -c Release -o /var/www/mangrove
```

Run it behind nginx or another reverse proxy (`X-Forwarded-*` headers are honoured). **Back up these two
locations, and keep them when you upgrade:**

| Path | Contents |
|---|---|
| `App_Data/` | `mangrove.db` (content, settings and activity log of the main website), `sites/<domain>/` (`site.db` and `uploads/` of every other website), `platform.db` (list of websites, domains, super admins), `jwt-signing.key` (signs login tokens), `keys/` (antiforgery keys) and `logs/` (system log files) |
| `wwwroot/uploads/` | Uploaded media of the main website |

The data folder can be moved with the `Mangrove__DataDirectory` environment variable (or `Mangrove:DataDirectory`
in `appsettings.json`). Database migrations apply automatically on start.

### Many websites

1. Log in to the main website as an administrator and open **/platform**. The first visit creates the super admin, an account separate from every website's users.
2. Open the main website's entry and add its own domain(s), starting with the one you are using. Until it has one, the main website answers every unknown domain; afterwards unknown domains get a 404.
3. **New website** asks for a name, domain, theme and administrator, then creates `App_Data/sites/<domain>/site.db`.
4. Point the domain's DNS at the server and add it to your reverse proxy with an HTTPS certificate. The proxy must pass the original host name (nginx: `proxy_set_header Host $host;`).

Logins, settings, uploads and activity logs are never shared between websites. The system log covers all of them, so only super admins can see it.
Removing a website moves its folder to `App_Data/removed-sites/`; nothing is deleted.

The panel is available on the main website's domains only. Set `Mangrove__PanelHost=panel.example.com` to give it a domain of its own.
If the super admin password is lost, delete the row from `Admins` in `platform.db` and open `/platform` again as an administrator of the main website.

### Sessions (JWT)

Signing in sets the `mangrove.session` cookie (HttpOnly, SameSite=Lax), which holds a JWT signed with HS256.
The token is signed, not encrypted: it carries the user id, name, email, role, website and a security stamp, never a password. A session only works on the website that issued it.
It lasts 14 days with sliding renewal, and every 5 minutes it is checked against the database, so a password change,
role change, deactivation or deletion signs the user out. The key is created at first start in `App_Data/jwt-signing.key`;
to share it across several servers set `Mangrove__Jwt__SigningKey` to a base64 key of at least 32 bytes
(`openssl rand -base64 64`). Changing or deleting the key signs everybody out.

### Logs

| Setting | Default | |
|---|---|---|
| `Mangrove:Logging:FileRetainDays` | `30` | Daily files `App_Data/logs/mangrove-YYYYMMDD.log` (rolls over at 50 MB too) |
| `Mangrove:Logging:ActivityRetainDays` | `365` | Activity entries older than this are deleted daily; `0` keeps them forever |
| `Serilog:MinimumLevel` | Information | Standard [Serilog configuration](https://github.com/serilog/serilog-settings-configuration), e.g. `"Override": { "Mangrove": "Debug" }` |

Every request is logged as one line (method, path, status, time, user, IP); static files are not.
The same output goes to the console, so `journalctl -u <service>` and `docker logs` show it too.

## Roles

| Role | Can |
|---|---|
| Subscriber | Edit their own profile, comment |
| Author | Write, publish and trash **their own** posts, upload media |
| Editor | Manage all posts, pages, categories, tags, comments and menus |
| Administrator | Everything on their own website, including users, settings and themes |
| Super admin | Manages the websites themselves at `/platform`. Not a user of any website |

## Themes

```
src/Mangrove.Cms/
├── Themes/
│   ├── Mangrove/            ← default theme (the full set of views)
│   │   ├── theme.json
│   │   ├── _Layout.cshtml   _Footer.cshtml   _PostCard.cshtml   _PostMeta.cshtml
│   │   ├── Index.cshtml     ← home (lead story + list), blog, archives and search
│   │   ├── Single.cshtml    ← posts and pages
│   │   └── NotFound.cshtml  Error.cshtml
│   └── Minimal/             ← overrides only _Layout + CSS
└── wwwroot/themes/<name>/   ← theme CSS, JS and images
```

Activate a theme from **Admin → Themes**. Views are looked up in the active theme, then in *Mangrove*.
A theme can also override account pages (`Themes/<Name>/Account/Login.cshtml`) and the menu
(`Themes/<Name>/Components/Menu/Default.cshtml`).

To reserve a theme for one website, name it in `theme.json`: `"sites": ["client.com"]` (the website's folder name under `App_Data/sites`, or `default`).
Other websites don't see it. Themes are compiled into the app, so a new theme needs a new build.

## Project layout

```
src/Mangrove.Cms/
├── Areas/Admin/      dashboard controllers + views
├── Areas/Platform/   super admin panel (websites, domains, system log)
├── Controllers/      public site, account, setup wizard
├── Data/             EF Core DbContext + migrations
├── Models/           entities + view models
├── Services/         settings, slugs, Markdown rendering, media, themes, auth
├── Themes/           public-site themes
└── wwwroot/          admin CSS/JS, theme assets, uploads
```

## Roadmap

- [ ] Revisions / autosave
- [ ] Image resizing and thumbnails
- [ ] Custom fields and custom post types
- [ ] Plugin/hook system
- [ ] WordPress WXR import
- [ ] Multi-language content

## Third-party

Bundled locally (no CDN): [SortableJS](https://sortablejs.github.io/Sortable/) 1.15.7 for the menu builder (MIT, `wwwroot/lib/sortablejs`), Literata and Schibsted Grotesk fonts (SIL OFL, `wwwroot/fonts`). NuGet: Markdig, HtmlSanitizer, ExcelDataReader, Microsoft.IdentityModel.JsonWebTokens (all MIT), Serilog (Apache-2.0).

## Contributing

PRs welcome. See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[MIT](LICENSE)
