# AWS test data

Copies of public samples, downloaded 2026-12-28. The only content change: `sessionToken` values in `stratus-logs` are replaced with `REDACTED`. Each folder holds its source's licence.
The sets come from different accounts, so the logs do not match the configurations.

| Folder | Source (commit) | Contents | Licence |
|---|---|---|---|
| `stratus-logs` | DataDog/stratus-red-team `2b63bed`, `docs/detonation-logs` | CloudTrail events, one file per attack technique | Apache-2.0 |
| `cloudmapper-demo` | duo-labs/cloudmapper `ec8fbf2`, `account-data/demo` | AWS CLI output of one demo account | BSD-3-Clause |
| `cloudsplaining-iam` | salesforce/cloudsplaining `68ae145`, `test/files` | One `get-account-authorization-details` export | BSD-3-Clause |

Two files in `cloudmapper-demo/us-east-1` were renamed because their paths were too long for Windows:
`ecs-describe-tasks/myecs-task.json` and `elbv2-describe-load-balancer-attributes/app-demo.json`.
