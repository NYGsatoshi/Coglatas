# GitHub repository transfer to Coglatate

The product repository moved from `NYGsatoshi/Coglatas` to
`Coglatate/Coglatas`. Its GitHub repository ID is `1261244608`. The earlier
`Coglatas/Coglatas` name is also recorded in the governance transfer history.
To update a product checkout, run:

```sh
git remote set-url origin https://github.com/Coglatate/Coglatas.git
git remote -v
```

## Repository and maintainer identity

- Use `github.repository_id` or `GITHUB_REPOSITORY_ID` to identify an execution
  in the canonical repository. Construct same-repository PR queries, workflow
  refs and API URLs from GitHub's current repository name.
- GitHub account `NYGsatoshi` (GitHub user ID `285141121`) remains the designated individual for
  maintainer-only analysis and recovery. The PR head owner for branches in
  this repository is the organization `Coglatate`.
- The required contexts and producers are listed in
  [the required-check registry](../../governance/required-checks.json).
  Compare the effective rules on `main` to that registry.
- Historical campaign manifests, approval comments, run receipts and release
  digests retain the identities recorded when they were produced.

## Verify integrations after the transfer

| Integration | Verification |
| --- | --- |
| GitHub Actions and rulesets | On a fresh PR, check the required producers on the current head. After merge, inspect a fresh Main push and the Main check receipts. Verify any self-hosted runner group used by the repository allows the new organization repository. |
| SonarQube Cloud | Check the GitHub App installation on the destination and the binding of the existing Sonar project. Confirm the router selects the exact head of an open same-repository PR pushed by the designated maintainer, the scan uploads, and the app reports its Quality Gate on that SHA. Use the Sonar organization and project keys shown by the existing service. |
| Licensed builds and Qodana | Verify the expected licensed job can access its configured environment and completes. When Qodana is enabled, check that its GitHub integration can report a fresh analysis. |
| Container releases | New release workflows derive `ghcr.io/coglatate/coglatas` from the current repository. Existing GHCR packages stay in the original owner's namespace. Check the package's Actions access and any deployment that pulls a previously published digest before switching it to a newly published image. |
| Other installed apps | For any expected PR review or status that is absent, check the app's installation scope in the organization and the repository selection in its service. Confirm delivery on a new PR head. |

See [GitHub's repository transfer documentation](https://docs.github.com/en/repositories/creating-and-managing-repositories/transferring-a-repository)
and [package permissions after transfers](https://docs.github.com/en/packages/learn-github-packages/about-permissions-for-github-packages#about-repository-transfers).
