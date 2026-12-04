import json
from pathlib import Path

import pytest

from qsys_mcp import server

EXAMPLES = Path(__file__).parents[1] / "examples"


def test_every_guide_topic_loads():
    for topic in server.GUIDES:
        assert server.guide(topic).strip()


def test_unknown_topic_is_an_error():
    with pytest.raises(Exception, match="Unknown topic"):
        server.guide("nope")


def test_packaged_example_matches_repo_example():
    """The guide's example is examples/boardroom.json with its Lua inlined (make_boardroom_spec.py writes both)."""
    repo = json.loads((EXAMPLES / "boardroom.json").read_text(encoding="utf-8"))
    for c in repo["components"]:
        tc = c.get("text_controller", {})
        if "lua_file" in tc:
            tc["lua"] = (EXAMPLES / tc.pop("lua_file")).read_text(encoding="utf-8")
    assert json.loads(server.guide("example")) == repo
