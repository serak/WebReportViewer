# Releasing to nuget.org

Two packages are published: **WebReportViewer.RptFormat** (the `.rpt` reader and PDF renderer)
and **WebReportViewer.AspNetCore** (the viewer and endpoints, which depends on RptFormat). Both
carry the same version, with a `.snupkg` of symbols each.

## Once

1. Sign in to [nuget.org](https://www.nuget.org) with a Microsoft account.
2. Under your account, **Trusted Publishing**, add a policy: repository owner and name of this
   repository on GitHub, workflow file `publish.yml`.
3. In the GitHub repository, **Settings › Secrets and variables › Actions**, add the secret
   `NUGET_USER` with your nuget.org profile name (not your email).
4. If the repository moves, update `RepositoryUrl` and `PackageProjectUrl` in
   `Directory.Build.props` and the policy on nuget.org.

## Each release

1. Make sure CI is green on `main`.
2. Tag and push: `git tag v0.2.0` then `git push origin v0.2.0`.
3. The **Publish to nuget.org** workflow builds, tests, packs with the tag's version and pushes.
   nuget.org validates and indexes new packages in a few minutes to an hour.

A version can't be published twice, and nuget.org never deletes one, only unlists it. Use
pre-release versions (`v0.2.0-preview.1`) to try a release first.

## By hand

```powershell
dotnet pack WebReportViewer.slnx -c Release -p:Version=0.2.0 -o artifacts/packages
dotnet nuget push "artifacts\packages\*.nupkg" --api-key <key> --source https://api.nuget.org/v3/index.json
```

The key comes from nuget.org, **API Keys**; give it push rights for `WebReportViewer.*` only.
