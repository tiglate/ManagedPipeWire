# Publish ManagedPipeWire

The [Publish to NuGet workflow](../.github/workflows/publish-nuget.yml) runs when you publish a GitHub Release. It checks out the tagged commit, runs the daemon-independent tests, and publishes the resulting package to NuGet.org. The release tag sets the package version. For example, `v1.0.0` publishes `ManagedPipeWire` version `1.0.0`, and `v1.1.0-rc.1` publishes version `1.1.0-rc.1`.

## One-time setup

1. In the GitHub repository, open **Settings → Environments** and create an environment named `nuget`. Under **Environment variables**, add `NUGET_USER` with your **NuGet.org profile username**. Leave required reviewers unset for automatic publishing.
2. On NuGet.org, sign in with the account that will publish the package. From your account menu, open **Trusted Publishing** and add a policy with the following values.

   | Field | Value |
   | --- | --- |
   | Repository owner | `tiglate` |
   | Repository | `ManagedPipeWire` |
   | Workflow file | `publish-nuget.yml` |
   | Environment | `nuget` |
   | Package glob | `ManagedPipeWire` |
   | Scope | Publish new packages and package versions |

   If an organization will own the package, select it as the policy owner and configure `NUGET_USER` with your individual profile username. [NuGet Trusted Publishing documentation](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)

## Publish a release

1. Make sure the workflow exists on `main` and choose a new version.
2. In **Releases → Draft a new release**, create the corresponding tag from `main`, add release notes, and publish the release. If you select an existing tag, it must point to the commit you intend to publish and contain the workflow.
3. Open **Actions → Publish to NuGet** to check the run. After NuGet validates and indexes the result, verify the [package listing](https://www.nuget.org/packages/ManagedPipeWire). [GitHub release triggers](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#release) · [NuGet validation and indexing](https://learn.microsoft.com/en-us/nuget/nuget-org/publish-a-package#package-validation-and-indexing)

If authentication fails, verify the username and the policy fields above, then rerun the failed job. If NuGet already accepted that version, use a new version for any corrections. [NuGet package publish API](https://learn.microsoft.com/en-us/nuget/api/package-publish-resource)
