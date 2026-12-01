# Site recipes

Each `*.yaml` file here teaches Statement Downloader one website. They are built into the
app, and each file's `tests:` samples run with `dotnet test`.

| Recipe | Site | Last verified |
|---|---|---|
| [american-express](american-express.yaml) | American Express personal card statements, several cards on one login (a Chrome window; a code on new devices) | 2026-11-27 |
| [att](att.yaml) | AT&T bills (a Chrome window; a puzzle and a code on new devices) | 2026-11-29 |
| [bank-of-america](bank-of-america.yaml) | Bank of America bank and credit card statements (a Chrome window; a code on new devices) | 2026-11-25 |
| [capital-one](capital-one.yaml) | Capital One credit card statements, Discover cards included, several cards on one login (a Chrome window; a code on new devices) | 2026-11-27 |
| [chase](chase.yaml) | Chase bank and credit card statements (a visible window; a code on new devices) | 2026-11-20 |
| [fulton-county-water](fulton-county-water.yaml) | Fulton County, GA water & sewer (bills with a PDF online only) | 2026-11-29 |
| [georgia-natural-gas](georgia-natural-gas.yaml) | Georgia Natural Gas, GA natural gas (a Chrome window) | 2026-11-29 |
| [georgia-power](georgia-power.yaml) | Georgia Power, GA electric (a Chrome window; a human check that usually passes by itself) | 2026-11-20 |
| [happen-bank](happen-bank.yaml) | Happen Bank (formerly LendingClub Bank) savings statements, current and previous year (a Chrome window; a code on new devices) | 2026-11-29 |
| [merrill](merrill.yaml) | Merrill Edge CMA, brokerage and IRA statements, about the last eight years, several accounts on one login (a Chrome window) | 2026-12-01 |
| [citi](citi.yaml) | Citi credit card statements, last 24 months, several cards on one login (a Chrome window; a code on new devices) | 2026-11-28 |
| [dekalb-water](dekalb-water.yaml) | DeKalb County, GA water & sewer | 2026-11-20 |
| [republic-services](republic-services.yaml) | Republic Services, waste & recycling (a Chrome window; a human check that usually passes by itself) | 2026-11-20 |
| [sawnee-emc](sawnee-emc.yaml) | Sawnee EMC, GA electric (SmartHub; a Chrome window) | 2026-11-29 |
| [roswell-utilities](roswell-utilities.yaml) | City of Roswell, GA utility bills (Tyler sign-in; a Chrome window) | 2026-11-29 |
| [scana-energy](scana-energy.yaml) | SCANA Energy, GA natural gas | 2026-11-20 |
| [synchrony](synchrony.yaml) | Synchrony store credit cards (Lowe's and others), last six statements, several cards on one login (a Chrome window; a code on new devices) | 2026-11-28 |
| [us-bank](us-bank.yaml) | U.S. Bank credit card statements (a Chrome window; a code on new devices) | 2026-11-28 |
| [vanguard](vanguard.yaml) | Vanguard brokerage and IRA statements, current and previous six years, several accounts on one login (a Chrome window; a code on new devices) | 2026-12-01 |
| [westfield](westfield.yaml) | Westfield Insurance policy bills (a code on new devices) | 2026-11-24 |

Format and how to write one: [docs/site-recipes.md](../docs/site-recipes.md).
Contributions welcome — please use made-up numbers in `tests:` and never attach real bills.
