# File-system driver and licensing options

- **Status:** Decision support, 2026-12-19. **Licence decided 2026-12-21:** the core
  app is AGPL-3.0-only, Copyright (C) 2026 Cyclone Software, with commercial licences,
  a paid branded installer and a separate configuration server as the paid offering.
  The file-system driver options below remain open. This is not legal advice: have counsel confirm the licence
  conclusions before a commercial launch.
- **Question:** DriveLink may become a commercial product. Which file-system layer, and
  which licence model, fit that?

## Where DriveLink depends on WinFsp today

- `Services/SftpFileSystem.cs` (about 1,300 lines) derives from WinFsp's
  `Fsp.FileSystemBase` and implements its callbacks: Open, Create, Overwrite, Read,
  Write, Cleanup, Close, Rename, SetFileSize, SetBasicInfo, ReadDirectoryEntry and
  GetSecurityByName. `MountService` drives `Fsp.FileSystemHost`.
- Everything below that layer is driver-independent and would survive a change of
  driver: the SFTP pool, write-behind, caches, host-key trust, configuration, UI and
  installer logic.
- The installer bundles the unmodified WinFsp MSI, and the About window shows the
  WinFsp notice, as the FLOSS exception requires.

## Licence facts (checked 2026-12-19)

- **WinFsp:** GPLv3 with a FLOSS exception. Software under an open-source licence may
  link and redistribute it if it shows the WinFsp notice and a repository link, and is
  not linked or distributed with proprietary software (see `THIRD-PARTY-NOTICES.md`).
  A **commercial licence** costs USD 6,000 per 3 years for one named team of up to 10
  developers, or USD 2,400 per 3 years for one named individual. It has no royalties
  and no support, and it permits rebranding WinFsp.
  ([winfsp.dev/com](https://winfsp.dev/com/))
- **Dokany:** the driver (`dokan2.sys`) and user-mode library (`dokan2.dll`) are
  LGPLv3. The .NET binding DokanNet is MIT.
  ([Dokany README](https://cdn.jsdelivr.net/gh/dokan-dev/dokany@master/README.md),
  [DokanNet on NuGet](https://www.nuget.org/packages/DokanNet))
- **CBFS Connect (Callback Technologies):** commercial, sold as per-developer
  subscriptions. One reseller lists about USD 2,499 per developer per year with
  support. Whether redistribution is royalty-free must be confirmed with the vendor.
  ([Callback subscriptions](https://callback.com/subscriptions/order),
  [ComponentSource](https://www.componentsource.com/product/cbfs-developer-subscription/licensing))
- **Cloud Files API and ProjFS:** part of Windows, with no extra licence.

## Options

| Option | Licence fit | Code change | Cost | Main risk |
|---|---|---|---|---|
| **A. GPLv3 core on WinFsp, sell installers and services** | Fits the FLOSS exception | Licence files only | None | Anyone may legally redistribute the GPL build, including paid installers they bought |
| **B. WinFsp commercial licence, any core licence** (PolyForm, proprietary, dual) | Fits | Licence files only | USD 6,000 per 3 years (team) | Recurring fee; no support from the vendor |
| **C. Port to Dokany** | LGPL allows a closed-source app if you ship the unmodified DLL and driver, dynamically linked and replaceable | Rewrite the `SftpFileSystem` adapter and `MountService` hosting; full re-test (conformance, fault, soak) | Development time | Different callback semantics and performance; WinFsp is generally regarded as faster and more conformant |
| **D. Port to CBFS Connect** | Fits a proprietary product | Same scale as C | Subscription per developer | Vendor lock-in; ongoing fees |
| **E. Cloud Files API** (OneDrive-style placeholders) | No driver licence | Redesign as a sync engine with a local cache; no longer a live drive letter | Large development effort | Different product behaviour: offline cache, hydration and conflicts |
| **F. ProjFS** | No driver licence | Redesign | Large | Built for read-mostly projection; poor fit for a read/write drive |

## Your proposed model under option A

The core is GPLv3. Paid offerings are a packaged installer, branded-installer
customisation, and possibly a central configuration server.

- **Works with WinFsp's exception:** GPLv3 is an open-source licence, so the core and
  its installer may bundle WinFsp at no cost.
- **Paid installers:** selling them is allowed. Buyers receive GPL rights and can
  redistribute, so price them on convenience, signing, updates and support rather
  than exclusivity.
- **Branded installers:** they must still show the WinFsp notice and link. Hiding or
  renaming WinFsp itself needs the commercial licence (option B).
- **Configuration server:** keep it a separate product that only talks to DriveLink
  over HTTPS, which the existing `ConfigUrl` already supports. Do not link it into the
  app or ship it in the same installer or package, because the exception excludes
  distribution with proprietary software. It can stay proprietary.
- **Contributions:** if you may ever sell a non-GPL edition, require a contributor
  licence agreement (or copyright assignment) from the first outside pull request.
  Otherwise you cannot relicense their code.
- **Timing:** a public GPLv3 release dated before your new employment starts gives
  third-party evidence of prior work. Make sure the commits and the release carry your
  name; three commits currently show "unknown <none>".

## Suggested direction

Option **A** matches your plan with no engineering cost and no fees. Option **B** is
the fallback if you later want a non-GPL core: it is cheaper than porting, and porting
(C or D) only pays off if WinFsp's fee or terms become a problem. Options E and F
change what the product is.

Next steps: decide the core licence, then add a CLA, and update `LICENSE`, `README`,
`CONTRIBUTING`, `THIRD-PARTY-NOTICES` and the About window text in one reviewed change.
