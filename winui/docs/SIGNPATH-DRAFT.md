# D1V for Windows SignPath application

## Eligibility to verify

D1V and the pinned d1vd source use MIT licenses. Windows 2.0.1 was released on GitHub as an unsigned Inno Setup preview for x64 and ARM64.

Both downloaded installer hashes matched the build manifests in [GitHub Actions run 50752883690](https://github.com/d1vai/d1v-app/actions/runs/50752883690). The build reported 465 app files per architecture. The release license reports listed 14 NuGet entries per architecture, with 182 Cargo entries for x64 and 185 for ARM64. These are CI inventory counts. The available extractors could not list the exact Inno Setup 6.7 installer payload independently.

| Dependency | Release license report |
| --- | --- |
| .NET runtime 9.0.23 | MIT |
| Windows App SDK 2.7.2 | Microsoft redistributable terms |
| WebView2 SDK 1.0.3719.77 | Proprietary entry. The license report alone cannot establish whether the full Evergreen Runtime is bundled. |
| Win2D 1.4.0 | NuGet license unresolved in the report. |

Ask SignPath whether the actual redistributed components qualify for its System Libraries exception. If they do not, assess a build that depends on separately installed runtimes. Disclose the app's assisted desktop workflows and verify the privacy controls required for the actual installer configuration.

The live Windows download page offered the unsigned 2.0.1 preview when checked. It had no SignPath attribution or Code signing policy section. Leave the optional Download URL blank in the application while this is being resolved. For a pre-approval download page, use the draft wording below once publication is authorized.

> Windows 2.0.1 is an unsigned preview. D1V is applying to the SignPath Foundation for future Windows release signing. Windows may display a SmartScreen warning for the current installers.

- [Windows 2.0.1 preview](https://github.com/d1vai/d1v-app/releases/tag/windows-v2.0.1)
- [SignPath Foundation conditions](https://signpath.org/terms)

## Code signing policy draft

Publish this text after verifying the team roles and agreeing the wording with SignPath. Add a visible **Code signing policy** link to the D1V home page and Windows download and release pages. Before approval, describe SignPath as a pending application and keep the preview's unsigned label. After approval, use the following credit for builds covered by the policy.

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org/).

- Authors are the D1V maintainers authorized to change the Windows client and daemon.
- Reviewers are the maintainers authorized to review source, dependency and release workflow changes.
- Approvers are the designated release maintainers who approve signing requests in SignPath.

Replace these descriptions with confirmed names or links to the corresponding GitHub teams before publication. Team members use MFA for GitHub and SignPath. Read the [D1V Privacy Policy](https://d1v.ai/docs/privacy-policy) for details on data handling.

## Release procedure after approval

1. Connect the approved GitHub repository to SignPath as a trusted build system. Configure the signing project, artifact definitions, origin verification and a production policy with manual approvers.
2. Build x64 and ARM64 on GitHub Actions from protected release refs. Build the pinned d1v-cli source and record both source revisions. Keep the existing tests and headless checks.
3. Submit artifacts from the same trusted workflow run. Configure signing for D1V-owned files and the approved installer format. Keep upstream signatures intact. Validate the order for signing inner PE files, the Inno Setup uninstaller and the outer installer before using this flow in production.
4. After manual approval, retrieve the signed artifacts. Validate Authenticode publisher and timestamps, test fresh install and upgrade on both architectures, and regenerate hashes and manifests from the signed bytes.
5. Publish to GitHub and the download mirror only after verification. Keep preview artifacts separate from the signed update feed.

[SignPath GitHub Actions integration](https://docs.signpath.io/trusted-build-systems/github)
