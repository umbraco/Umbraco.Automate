# Changelog - Umbraco.Automate.Slack

All notable changes to Umbraco.Automate.Slack will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [19.0.0](https://github.com/umbraco/Umbraco.Automate/compare/Umbraco.Automate.Slack@19.0.0-rc1...Umbraco.Automate.Slack@19.0.0) (2026-12-09)

### Internal

* Requires Umbraco CMS 19.0.0 or later. Bump to align with Umbraco.Automate 19.0.0 and Umbraco.Automate.OpenIddict 19.0.0.

## [19.0.0-rc1](https://github.com/umbraco/Umbraco.Automate/compare/Umbraco.Automate.Slack@18.0.6...Umbraco.Automate.Slack@19.0.0-rc1) (2026-11-12)

### ⚠ BREAKING CHANGE

* **core,openiddict,slack:** Requires Umbraco CMS 19 (19.0.0-rc1 or later) and .NET 11.

## [18.0.6](https://github.com/umbraco/Umbraco.Automate/compare/Umbraco.Automate.Slack@18.0.5...Umbraco.Automate.Slack@18.0.6) (2026-10-01)

### Internal

* Bump to align with Umbraco.Automate 18.5.0 and Umbraco.Automate.OpenIddict 18.1.5.

## [18.0.5](https://github.com/umbraco/Umbraco.Automate/compare/Umbraco.Automate.Slack@18.0.4...Umbraco.Automate.Slack@18.0.5) (2026-09-02)

### Internal

* Bump to align with Umbraco.Automate 18.4.0.

## [18.0.4](https://github.com/umbraco/Umbraco.Automate/compare/Umbraco.Automate.Slack@18.0.3...Umbraco.Automate.Slack@18.0.4) (2026-08-19)

### fix

* **provider:** Force client_secret_post for Slack OAuth token exchange ([9142bff](https://github.com/umbraco/Umbraco.Automate/commit/9142bff0a826de2a4e25af2a1ab8e73edf784b1e)), closes [#218](https://github.com/umbraco/Umbraco.Automate/issues/218)

## [18.0.3](https://github.com/umbraco/Umbraco.Automate/compare/Umbraco.Automate.Slack@18.0.1...Umbraco.Automate.Slack@18.0.3) (2026-08-10)

### Internal

* Bump to align with Umbraco.Automate 18.2.0 and Umbraco.Automate.OpenIddict 18.1.2.

## [18.0.1](https://github.com/umbraco/Umbraco.Automate/compare/Umbraco.Automate.Slack@18.0.0...Umbraco.Automate.Slack@18.0.1) (2026-07-22)

### Internal

* Bump to align with Umbraco.Automate 18.1.0 and Umbraco.Automate.OpenIddict 18.1.0.

## [18.0.0](https://github.com/umbraco/Umbraco.Automate/compare/Umbraco.Automate.Slack@18.0.0-beta...Umbraco.Automate.Slack@18.0.0) (2026-07-08)

### Internal

* Promote to stable 18.0.0 alongside Umbraco.Automate. No functional changes since 18.0.0-beta.

## [18.0.0-beta](https://github.com/umbraco/Umbraco.Automate/compare/Umbraco.Automate.Slack@17.0.0-beta...Umbraco.Automate.Slack@18.0.0-beta) (2026-06-24)

> This release targets **Umbraco CMS 18**.

### fix

* **slack:** Copy generated appsettings schema to consuming sites via buildTransitive ([9a95dba](https://github.com/umbraco/Umbraco.Automate/commit/9a95dbaa747720e0c0170d5e78b2764038702b4e))

## [17.0.0-beta](https://github.com/umbraco/Umbraco.Automate/releases/tag/Umbraco.Automate.Slack@17.0.0-beta) (2026-06-09)

### feat

* **slack:** Generate appsettings schema for Slack ([d00d7b1](https://github.com/umbraco/Umbraco.Automate/commit/d00d7b1448ddefbdb2e66380b6c897613aeaef2b))
* **slack:** Add Slack OAuth V2 event handlers for bot and user scopes ([c23e2c6](https://github.com/umbraco/Umbraco.Automate/commit/c23e2c68f9cb0785488b3617c454918026e7bbf9))
* **slack:** Validate Slack connection via auth.test ([5f50866](https://github.com/umbraco/Umbraco.Automate/commit/5f50866330722df11981be765fef6ac4a975b8f6))

### fix

* **slack:** Disable default Content items in Slack csproj ([988b8fe](https://github.com/umbraco/Umbraco.Automate/commit/988b8fe77df73fdea392c5dd775cf3429ea72ad1))
