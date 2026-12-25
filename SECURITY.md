# Security Policy

## Reporting a Vulnerability

Please report security issues privately via GitHub Security Advisories instead of opening a public issue.

## Security Model

- All user endpoints validate the authenticated Jellyfin user ID and reject `Guid.Empty`.
- Admin configuration endpoints (`GET/POST /Janthina/admin/config`) and Google Sheets sync require Jellyfin administrator elevation (`RequiresElevation`).
- Google Sheets webhook sync requires a non-empty shared `SECRET` and uses a `SemaphoreSlim` lock to prevent overlapping sync writes.
- Database maintenance runs safely with `PRAGMA user_version` migrations and parameterized SQLite queries.
