# Pipeline Assistant — working package

Type one sentence and get finished pipelines. The assistant writes the WatchList XML and the parameter-file entries, and checks both before anything is saved.

## What is inside
| Folder | What it is |
|---|---|
| `kb/` | Knowledge base: pools, releases, blocks, words, defaults and rules. These are the facts the assistant uses. |
| `engine/pipeline_assistant.py` | The working engine. It is the exact behaviour the C# version must copy. |
| `golden/` | 17 real requests, the pipelines you built by hand, and a test runner with 23 checks. All pass. |
| `Prompt_PipelineAssistant_CSharp.md` | Copilot prompt that builds the feature into the app. It is done when the same golden tests pass. |

## Try it now (any PC with Python 3 and PyYAML)
```
cd engine
python -I pipeline_assistant.py "SP2026 five nodes with patch" --params C:\TestControllerService\Parameters
python -I pipeline_assistant.py "warm setup for all releases" --params C:\TestControllerService\Parameters --xml
python -I pipeline_assistant.py "<request>" --params <dir> --watchlist <copy of WatchList.xml> --apply
python -I ..\golden\run_golden.py
```
Use `--apply` only on a copy of the WatchList until the C# version is in the app. It backs up each file. It is blocked while any FAIL is open.

## What it does with your words
1. **Understands** release names (and an attached P01), pool words, node names (with typo matching and a "did you mean" check), and test words.
2. **Asks once.** It asks only about what it can't work out, all in one question with clickable choices.
3. **Builds** each pipeline from the Library templates, in the fixed stage order.
4. **Checks** that every token resolves, no placeholder values remain, the patch build is set, the release supports patches, the templates exist, and the tags and triggers are unique.
5. **Applies** the changes as one set: the WatchList plus the parameter-file entries. Passwords stay untouched.
6. **Learns.** After 3 identical answers, a new word is used without asking. A conflicting answer stops it from being learned.
