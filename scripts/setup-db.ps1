# Creates the resq_rides database on the local PostgreSQL if it does not exist.
# Local development only — the API applies tables/roles/RLS itself at startup.
$ErrorActionPreference = "Stop"

$PgBin = "C:\Program Files\PostgreSQL\19\bin"
$env:PGPASSWORD = "1234"

$exists = & "$PgBin\psql.exe" -h localhost -p 5432 -U postgres -d postgres `
    -tAc "SELECT 1 FROM pg_database WHERE datname = 'resq_rides'"

if ($exists -ne "1") {
    & "$PgBin\createdb.exe" -h localhost -p 5432 -U postgres resq_rides
    Write-Host "Created database resq_rides."
} else {
    Write-Host "Database resq_rides already exists."
}
