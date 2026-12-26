# Portaqor's Dataverse solution

Import the security roles that Portaqor needs. Add your own role for your tables.

| Role | Give it to |
| --- | --- |
| Portaqor Service | Both application users (pages and jobs) |
| Portaqor Act For Contacts | Both application users, only when a site has `"ActAs": "PortalUser"`. It lets the holder act as any contact |
| Portaqor Admin | Staff who run the service |
| Portaqor Viewer | Staff who only look |

The two staff roles have no privileges. Their IDs are the defaults of `Portaqor:Admin:AdminRoleId` and
`Portaqor:Admin:ViewerRoleId`.

## Pack and import

1. Pack the solution:

   ```sh
   node pack.mjs out/Portaqor.zip
   ```

2. Import it in Power Apps (**Solutions**, **Import**), or:

   ```sh
   pac solution import --path out/Portaqor.zip
   ```

3. Assign the roles to the users.

If the import names a privilege, pack with `--no-standard-data-model` (no `adx_` tables) or
`--no-enhanced-data-model` (no `powerpagesite` tables).
