# Pull request review

A ready PR is reviewed automatically when it opens or leaves draft status through the FreeLLM API. The actor triggering the automatic run must have `write`, `maintain` or `admin` access. After new commits, trigger a review by posting a command in a new comment.

| Command | Provider | Mode |
| --- | --- | --- |
| `/review` | DeepSeek | Initial review |
| `/free-review` | FreeLLM | Initial review |
| `/review-retry` | DeepSeek | Re-review of fixes against the previous report |
| `/free-review-retry` | FreeLLM | Re-review of fixes against the previous report |

The command must be the entire comment, without spaces, additional text or a newline. Only users with `write`, `maintain` or `admin` access may trigger it. Legacy commands beginning with `@` are not supported.

Generation and validation of findings use the selected provider. There is no fallback between FreeLLM and DeepSeek. If configuration or an API call fails, the run fails and reports the reason without publishing a successful report. FreeLLM retries temporary network errors and HTTP 429/502/503/504 up to three times; DeepSeek does not retry requests automatically.

The report is published as a comment in Russian. Findings undergo independent validation before publication. Re-reviews always undergo this step and consider the replies of the PR author and the command initiator since the previous report. A different provider may perform the re-review. PRs are merged manually.

## Documentation language

Write repository documentation, changelogs and non-protocol review instructions in English. Preserve literal strings required by an output contract, localization resources and test fixtures. The automated reviewer still publishes reports in Russian; its fixed Russian headers, status labels and messages are protocol literals and must not be translated independently of the review implementation.


## GitHub configuration

The workflow and files under `.github/review/` must be in the repository's default branch. The handler, prompts, [project context](context.md) and [code rules](rules.md) are loaded from that branch. PR code is read through Git without checking it out or executing it. The `.agents/` directory is not required to run the review.

Repository secrets:

- `FREELLMAPI_URL` — the compatible API base URL without `/chat/completions`, for example `https://example.com/v1`.
- `FREELLMAPI_TOKEN` — the FreeLLM API token. Both the token and URL are required for automatic runs and FreeLLM commands.
- `DEEPSEEK_PR_REVIEW_TOKEN` — the DeepSeek API token for `/review` and `/review-retry`.

Optional repository variables:

- `FREELLMAPI_MODEL` — the FreeLLM model, defaulting to `auto`.
- `DEEPSEEK_PR_REVIEW_MODEL` — the DeepSeek model, defaulting to `deepseek-flash`.
- `DEEPSEEK_PR_REVIEW_EFFORT` — the DeepSeek `reasoning_effort` value, defaulting to `medium`.

Each mode requires only its own configuration. Missing FreeLLM configuration does not enable DeepSeek for automatic runs. Tokens are not stored in the repository or passed to the test workflow.

## Verification

From the repository root, using Node.js 22:

```sh
node --test .github/review/review.test.cjs
```

The tests use GitHub and provider API mocks and require neither tokens nor network access. A dedicated workflow runs them on pushes and PRs that change the review system.
