#!/usr/bin/env bash
# ResQ Ride Offers API — runnable curl test script (Git Bash).
# Mirrors the Postman collection. Prints "NAME -> HTTP_STATUS" per request.
#
# Usage:  bash postman/curl-requests.sh
# Requires: API running (dotnet run) and bash with curl + grep.

set -u
BASE="http://localhost:5000"
TENANT="a7424de3-3aa7-4264-a31f-5a437ceffad1"
TENANT_B="22222222-2222-2222-2222-222222222222"
D1="e2dc6ddc-6379-482e-96f2-3960e6ad3f04"
D2="2bc54952-d952-4fa5-a01c-a1d93cfe4a1b"
TS=$(date +%s)
BREF1="BOOK-$TS"
BREF2="BOOK2-$TS"
BREF3="BOOK3-$TS"

json_field() { grep -o "\"$1\":\"[^\"]*\"" | head -1 | cut -d'"' -f4; }

req() { # name expected_status curl-args...
  local name="$1" want="$2"; shift 2
  local out code
  out=$(curl -s -w $'\n%{http_code}' "$@")
  code=$(echo "$out" | tail -1)
  local mark="OK  "; [ "$code" = "$want" ] || mark="FAIL"
  printf "%s %-52s -> %s (want %s)\n" "$mark" "$name" "$code" "$want"
  echo "$out" | sed '$d' | head -c 400; echo
}

echo "=== 1. TOKENS ==="
OP_TOKEN=$(curl -s -X POST "$BASE/dev/token" -H "content-type: application/json" \
  -d "{\"kind\":\"operator\",\"tenantId\":\"$TENANT\"}" | json_field accessToken)
D1_TOKEN=$(curl -s -X POST "$BASE/dev/token" -H "content-type: application/json" \
  -d "{\"kind\":\"driver\",\"tenantId\":\"$TENANT\",\"driverId\":\"$D1\"}" | json_field accessToken)
D2_TOKEN=$(curl -s -X POST "$BASE/dev/token" -H "content-type: application/json" \
  -d "{\"kind\":\"driver\",\"tenantId\":\"$TENANT\",\"driverId\":\"$D2\"}" | json_field accessToken)
OPB_TOKEN=$(curl -s -X POST "$BASE/dev/token" -H "content-type: application/json" \
  -d "{\"kind\":\"operator\",\"tenantId\":\"$TENANT_B\"}" | json_field accessToken)
D1B_TOKEN=$(curl -s -X POST "$BASE/dev/token" -H "content-type: application/json" \
  -d "{\"kind\":\"driver\",\"tenantId\":\"$TENANT_B\",\"driverId\":\"$D1\"}" | json_field accessToken)
echo "tokens minted"

echo "=== 2. HAPPY PATH ==="
BODY1=$(curl -s -X POST "$BASE/v1/rides" \
  -H "Authorization: Bearer $OP_TOKEN" -H "content-type: application/json" \
  -H "Idempotency-Key: sh-$TS-create-001" \
  -d "{\"bookingRef\":\"$BREF1\",\"driverIds\":[\"$D1\",\"$D2\"]}")
RIDE_ID=$(echo "$BODY1" | json_field id)
echo "ride created: $RIDE_ID"
req "11 get ride" 200 "$BASE/v1/rides/$RIDE_ID" -H "Authorization: Bearer $OP_TOKEN"
req "12 driver1 declines" 200 -X POST "$BASE/v1/rides/$RIDE_ID/decline" \
  -H "Authorization: Bearer $D1_TOKEN" -H "Idempotency-Key: sh-$TS-dec-001" \
  -H "content-type: application/json" -d '{}'
req "13 driver2 accepts" 200 -X POST "$BASE/v1/rides/$RIDE_ID/accept" \
  -H "Authorization: Bearer $D2_TOKEN" -H "Idempotency-Key: sh-$TS-acc-001" \
  -H "content-type: application/json" -d '{}'
req "14 get ride final" 200 "$BASE/v1/rides/$RIDE_ID" -H "Authorization: Bearer $OP_TOKEN"

echo "=== 3. IDEMPOTENCY ==="
req "20 replay accept same key" 200 -X POST "$BASE/v1/rides/$RIDE_ID/accept" \
  -H "Authorization: Bearer $D2_TOKEN" -H "Idempotency-Key: sh-$TS-acc-001" \
  -H "content-type: application/json" -d '{}'
req "21 same key different body" 422 -X POST "$BASE/v1/rides" \
  -H "Authorization: Bearer $OP_TOKEN" -H "content-type: application/json" \
  -H "Idempotency-Key: sh-$TS-create-001" \
  -d "{\"bookingRef\":\"BOOK-DIFFERENT\",\"driverIds\":[\"$D1\"]}"

echo "=== 4. ERROR CASES ==="
RIDE2_ID=$(curl -s -X POST "$BASE/v1/rides" \
  -H "Authorization: Bearer $OP_TOKEN" -H "content-type: application/json" \
  -H "Idempotency-Key: sh-$TS-create-002" \
  -d "{\"bookingRef\":\"$BREF2\",\"driverIds\":[\"$D1\",\"$D2\"]}" | json_field id)
echo "ride2 created: $RIDE2_ID"
req "31 wrong driver accepts" 409 -X POST "$BASE/v1/rides/$RIDE2_ID/accept" \
  -H "Authorization: Bearer $D2_TOKEN" -H "Idempotency-Key: sh-$TS-acc-wrong" \
  -H "content-type: application/json" -d '{}'
req "32 operator accepts -> 403" 403 -X POST "$BASE/v1/rides/$RIDE2_ID/accept" \
  -H "Authorization: Bearer $OP_TOKEN" -H "Idempotency-Key: sh-$TS-acc-op" \
  -H "content-type: application/json" -d '{}'
req "33 driver creates -> 403" 403 -X POST "$BASE/v1/rides" \
  -H "Authorization: Bearer $D1_TOKEN" -H "content-type: application/json" \
  -H "Idempotency-Key: sh-$TS-create-driver" \
  -d "{\"bookingRef\":\"BOOK-X\",\"driverIds\":[\"$D1\"]}"
req "34 no token -> 401" 401 "$BASE/v1/rides/$RIDE_ID"
req "35 missing idempotency key" 400 -X POST "$BASE/v1/rides" \
  -H "Authorization: Bearer $OP_TOKEN" -H "content-type: application/json" \
  -d "{\"bookingRef\":\"BOOK-NOKEY\",\"driverIds\":[\"$D1\"]}"
req "36 bad json -> 400" 400 -X POST "$BASE/v1/rides" \
  -H "Authorization: Bearer $OP_TOKEN" -H "content-type: application/json" \
  -H "Idempotency-Key: sh-$TS-badjson" -d '{ not json ]'
req "37 tenantB reads -> 404" 404 "$BASE/v1/rides/$RIDE_ID" -H "Authorization: Bearer $OPB_TOKEN"
req "38 tenantB driver accepts -> 404" 404 -X POST "$BASE/v1/rides/$RIDE2_ID/accept" \
  -H "Authorization: Bearer $D1B_TOKEN" -H "Idempotency-Key: sh-$TS-acc-cross" \
  -H "content-type: application/json" -d '{}'
req "39 duplicate bookingRef -> 409" 409 -X POST "$BASE/v1/rides" \
  -H "Authorization: Bearer $OP_TOKEN" -H "content-type: application/json" \
  -H "Idempotency-Key: sh-$TS-create-dup" \
  -d "{\"bookingRef\":\"$BREF1\",\"driverIds\":[\"$D1\"]}"
req "40 six drivers -> 400" 400 -X POST "$BASE/v1/rides" \
  -H "Authorization: Bearer $OP_TOKEN" -H "content-type: application/json" \
  -H "Idempotency-Key: sh-$TS-create-6" \
  -d "{\"bookingRef\":\"BOOK-MANY\",\"driverIds\":[\"$D1\",\"$D1\",\"$D1\",\"$D1\",\"$D1\",\"$D1\"]}"

echo "=== 5. EXPIRY ==="
RIDE3_ID=$(curl -s -X POST "$BASE/v1/rides" \
  -H "Authorization: Bearer $OP_TOKEN" -H "content-type: application/json" \
  -H "Idempotency-Key: sh-$TS-create-expiry" \
  -d "{\"bookingRef\":\"$BREF3\",\"driverIds\":[\"$D1\",\"$D2\"]}" | json_field id)
echo "expiry ride: $RIDE3_ID — waiting 35s for the worker..."
sleep 35
req "51 offer moved to driver2" 200 "$BASE/v1/rides/$RIDE3_ID" -H "Authorization: Bearer $OP_TOKEN"
req "52 driver1 late accept -> 409" 409 -X POST "$BASE/v1/rides/$RIDE3_ID/accept" \
  -H "Authorization: Bearer $D1_TOKEN" -H "Idempotency-Key: sh-$TS-acc-late" \
  -H "content-type: application/json" -d '{}'
req "53 driver2 accepts -> 200" 200 -X POST "$BASE/v1/rides/$RIDE3_ID/accept" \
  -H "Authorization: Bearer $D2_TOKEN" -H "Idempotency-Key: sh-$TS-acc-after" \
  -H "content-type: application/json" -d '{}'

echo "=== DONE ==="
