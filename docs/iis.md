# Deploying to IIS

Status. This runbook was written and checked against the Release publish output. The API was not deployed to IIS.

## 1. Set Up Windows Server and IIS

1. Install the Web Server (IIS) role and management tools. Install the .NET 10 ASP.NET Core Hosting Bundle after IIS so that it registers the ASP.NET Core Module (ANCM). If the bundle was installed first, repair it. Restart IIS services or reboot during a maintenance window.
2. Create a dedicated application pool. Set **.NET CLR version** to **No Managed Code**, use Integrated pipeline mode, and use a worker process that matches the runtime architecture. With in-process hosting, ANCM starts .NET inside the IIS worker process.
3. Create the IIS site and point it at the publish directory. Assign the dedicated pool and grant its identity read and execute access. Keep write access limited to directories that need it, such as a temporary diagnostic log directory. Use anonymous IIS authentication so that the API can validate OIDC bearer tokens itself.
4. Bind HTTPS on port 443 for the site's DNS name. Install a certificate with its private key in the local computer certificate store, verify the chain and hostname, and select it in the IIS binding. Use SNI if multiple HTTPS sites share the same IP and port. Use HTTPS for the load balancer's backend connections and probes as well.

[Microsoft IIS hosting guide](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/?view=aspnetcore-10.0)

## 2. Set the Application Configuration

Set these environment variables for the worker process through server configuration or the deployment system. Recycle the app pool after changing them.

| Variable | Value |
| --- | --- |
| `ASPNETCORE_ENVIRONMENT` | `Production` |
| `Database__Provider` | `SqlServer` |
| `Database__InitializeOnStartup` | `false` |
| `ConnectionStrings__Default` | For Windows integrated authentication, `Server=sql.example.gov;Database=LicensingWorkflow;Integrated Security=True;Encrypt=True;TrustServerCertificate=False` |
| `Auth__Authority` | The OIDC authority URL |
| `Auth__Audience` | The API audience in the access token |
| `Gateway__Key` | Set only if an upstream gateway is configured to send the matching `X-Gateway-Key` header |

For integrated authentication, use a domain identity such as a group managed service account for the pool and grant that identity access in SQL Server. The SQL Server certificate must be trusted by the web server. Initialize an empty database once as an operator with `dotnet LicensingWorkflow.Api.dll --initialize-database`. Apply existing database upgrades ahead of the rollout with the database administrator. [Migration runbook](high-availability.md#zero-downtime-migration-runbook)

Keep passwords and gateway keys out of the publish package, `web.config`, and checked-in deployment files. IIS app pool environment settings persist in IIS configuration. For values that contain secrets, use the site's approved secret store and deployment mechanism to supply them to the process without writing them into those files. A passwordless SQL connection string can be set in IIS app pool configuration.

## 3. Publish and Deploy

Publish the web project from the repository root.

```sh
dotnet publish src/LicensingWorkflow.Api -c Release -o /tmp/lwa-publish
```

The Release publish on macOS generated this `web.config`.

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <location path="." inheritInChildApplications="false">
    <system.webServer>
      <handlers>
        <add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" />
      </handlers>
      <aspNetCore processPath="dotnet" arguments=".\LicensingWorkflow.Api.dll" stdoutLogEnabled="false" stdoutLogFile=".\logs\stdout" hostingModel="inprocess" />
    </system.webServer>
  </location>
</configuration>
```

Retain the published `web.config` with the rest of the artifact. For a file copy, save the current release and place `app_offline.htm` in the site's physical root. ANCM serves that file and shuts down the app so that the copy can replace locked files. Wait for the worker to release the files, copy the complete new publish output, and remove files left over from the old release. Leave `app_offline.htm` in place until the copy finishes. Remove it to bring the site back up. With Web Deploy, enable the `AppOffline` rule to take the app offline during the sync.

## 4. Check the Site and Logs

- Request `https://<site-hostname>/health/ready`. Expect HTTP 200 and `Healthy`. The check includes SQL Server connectivity and accepts requests without a token or gateway key. Call an authenticated API endpoint with a test token for the separate OIDC check.
- Use the IIS access logs for HTTP status and substatus codes. Check the Windows Application event log for ANCM startup errors, and collect application logs through the site's normal logging system.
- For startup troubleshooting, temporarily set `stdoutLogEnabled="true"` and give the app pool identity write access to the configured log directory. Reproduce the startup failure, collect the log, and set it back to `false`. ANCM stdout logging has no built-in rotation.

## 5. Roll Out to a Web Farm

1. Use scripted site setup or IIS Shared Configuration to keep bindings, site settings, and pools consistent. Install the Hosting Bundle and provision certificates, content, and any node-specific settings on each server. Deploy the same publish artifact to every node and use the same SQL Server database and OIDC configuration.
2. Put the servers behind IIS Application Request Routing (ARR) or a hardware load balancer. Configure HTTPS probes for `/health/ready` with the site's host name and expect HTTP 200. Check each node directly from the management network before admitting traffic.
3. Drain one node and wait for active requests to finish. Deploy to it, check its health and an authenticated request, and then return it to rotation. Repeat node by node. Keep shared database changes compatible with both releases for the duration of the rollout.
4. If a node fails its checks, leave it drained and pause the rollout. Restore the previous publish artifact and compatible configuration, repeat the checks, and return the node to rotation. If other nodes already received the failed release, roll them back one at a time.
