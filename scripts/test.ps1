# Runs the full test suite. Integration tests need a real PostgreSQL; this points
# them at the local server (password is the local dev default).
$ErrorActionPreference = "Stop"

$env:RESQ_TEST_ADMIN_CONNECTION =
    "Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=1234"

dotnet test ResQ112Rider.sln
