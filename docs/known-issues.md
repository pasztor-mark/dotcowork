# Known issues

## dotwire 0.6.0 does not remove `name/slot` members

Session identities are `<name>/<slot>` (for example `mark/1`). `Dotwire.Host` sends member removal as
`DELETE /admin/rooms/{roomId}/members/mark%2F1`. dotwire 0.6.0 binds the `userId` route value without decoding `%2F`,
so it deletes `user_id = 'mark%2F1'`, matches nothing, and still answers `204`. The same applies to
`DELETE /admin/users/{userId}/role` and `POST /admin/users/{userId}/erase`.

**Impact.** `DELETE /v1/rooms/{id}` and `DELETE /v1/rooms/{id}/members/{name}` still run the dotwire removal (best effort),
but the dotwire membership stays. A session keeps access until its current token expires (at most 15 minutes,
`TokenTtlMinutes`). The join service refuses session create and refresh for closed rooms (`404`) and removed members
(`401`), so no new token is minted after that point.

**Repro** (dev stack, `$T` = admin token for `host-admin` signed with `dev/.secrets/jwt.key`):

```sh
U=http://127.0.0.1:18080/admin/rooms/$(uuidgen | tr A-Z a-z)/members
curl -s -H "Authorization: Bearer $T" -H 'content-type: application/json' \
  -d '{"userIds":["probe/1","probe-2"],"ensureMemberRole":true}' $U      # 200
curl -s -o /dev/null -w '%{http_code}\n' -X DELETE -H "Authorization: Bearer $T" "$U/probe%2F1"  # 204
curl -s -o /dev/null -w '%{http_code}\n' -X DELETE -H "Authorization: Bearer $T" "$U/probe-2"    # 204
curl -s -H "Authorization: Bearer $T" $U   # {"members":["probe/1"]}
```

**When fixed.** Once dotwire decodes the user id route value, restore the strict check in
`src/Dwa.Tests/JoinDotwireIntegrationTests.cs`: after `DELETE /v1/rooms/{id}`, the existing session token must get
`403` on `GET /rooms/{id}/messages`.
