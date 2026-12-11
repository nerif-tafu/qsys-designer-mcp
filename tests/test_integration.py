"""Builds, reads back and checks the boardroom example with every installed Designer version.
Skipped when Designer isn't installed (e.g. on CI). Nothing outside pytest's tmp_path is written."""
import json
from pathlib import Path

import pytest

from qsys_mcp import designs, headless

EXAMPLES = Path(__file__).parent.parent / "examples"
INSTALLS = headless.installs()


@pytest.mark.skipif(not INSTALLS, reason="Q-SYS Designer is not installed")
@pytest.mark.parametrize("inst", INSTALLS, ids=[i.version for i in INSTALLS])
def test_boardroom_build_read_check(inst, tmp_path):
    spec = json.loads((EXAMPLES / "boardroom.json").read_text(encoding="utf-8"))
    rules = json.loads((EXAMPLES / "boardroom_checks.json").read_text(encoding="utf-8"))
    out = tmp_path / "boardroom.qsys"
    built = designs.build(spec, str(out), designer_version=inst.version, base_dir=str(EXAMPLES))
    assert built["components"] == 30 and built["wires"] == 51 and built["uci_elements"] == 41
    assert not built["warnings"] and not built["unconfirmed_values"]

    d = designs.read(str(out))
    assert d["designer"] == inst.version and d["saved_by"] == inst.version
    assert d["core"]["model"] == "Core 8 Flex"
    names = {c["name"]: c for c in d["components"]}
    assert names["AEC_01"]["class"] == "acoustic_echo_canceler_simd"
    assert names["ROOM_MODE"]["script_access"] == "External" and names["SPK_EQ"]["script_access"] == "None"
    assert names["FLEX_IN"]["values"]["channel_1_preamp_gain"]["position"] == pytest.approx(36 / 64)

    result = designs.check(d, rules["paths"], rules["allow_unconnected"])
    assert result["failed"] == 0, [r for r in result["results"] if not r["pass"]]


@pytest.mark.skipif(not INSTALLS, reason="Q-SYS Designer is not installed")
def test_probe_unknown_class_is_reported_not_fatal():
    out = headless.run({"command": "probe", "classes": [{"class": "gain"}, {"class": "no_such_block"}], "placeables": False})
    assert "pins" in out["classes"][0]
    assert "unknown device class" in out["classes"][1]["error"]


PLUGIN = Path(__file__).parent / "fixtures" / "minimal_plugin.lua"


def _small_spec():
    return {
        "core": {"model": "Core 8 Flex"},
        "pages": ["Main"],
        "components": [
            {"name": "SRC", "class": "gain", "x": 0, "y": 0},
            {"name": "DST", "class": "gain", "x": 400, "y": 0},
            {"name": "TC", "class": "device_controller_script", "x": 0, "y": 200, "script_access": "All",
             "text_controller": {"controls": [{"name": "Mode", "type": "knob", "unit": "Integer", "min": 1, "max": 2, "count": 2}],
                                 "lua": "for i = 1, 2 do Controls.Mode[i].EventHandler = function() end end"}},
        ],
        "wires": [["SRC.out.1", "DST.in.1"]],
        "graphics": [{"page": "Main", "type": "text", "text": "Note one", "x": 0, "y": -60, "w": 300, "h": 20}],
    }


@pytest.mark.skipif(not INSTALLS, reason="Q-SYS Designer is not installed")
@pytest.mark.parametrize("inst", INSTALLS, ids=[i.version for i in INSTALLS])
def test_edit_adds_plugin_inserts_block_changes_controller_and_text(inst, tmp_path):
    base = tmp_path / "base.qsys"
    designs.build(_small_spec(), str(base), designer_version=inst.version)
    before = designs.read(str(base))
    tc = next(c for c in before["components"] if c["name"] == "TC")
    config = json.loads(tc["properties"]["config"])
    for spec in config["ControlSpecs"]:
        spec["Count"] = 1.0
    code = "Controls.Mode.EventHandler = function() end"

    out = tmp_path / "edited.qsys"
    res = designs.edit(str(base), str(out),
                       unwire=[["SRC.out.1", "DST.in.1"]],
                       set=[{"component": "TC", "properties": {"config": json.dumps(config), "code": code}, "code": code}],
                       graphics=[{"page": "Main", "match": "Note one", "text": "Note two"}],
                       add=[{"name": "MID", "class": "gain", "page": "Main", "x": 200, "y": 0},
                            {"name": "PLUG", "plugin_file": str(PLUGIN), "page": "Main", "x": 0, "y": 400,
                             "properties": {"Greeting": "hi"}}],
                       wire=[["SRC.out.1", "MID.in.1"], ["MID.out.1", "DST.in.1"]])
    assert res["added"][1]["class"] == "%PLUGIN%_qsys-designer-mcp.tests.minimal"

    after = designs.read(str(out))
    changes = designs.diff(before, after)["changes"]
    assert sorted(c["name"] for c in changes.pop("components_added")) == ["MID", "PLUG"]
    assert changes.pop("wires") == {"removed": [("SRC.out.1", "DST.in.1")],
                                    "added": [("MID.out.1", "DST.in.1"), ("SRC.out.1", "MID.in.1")]}
    tc_changes = changes.pop("components_changed")
    assert list(tc_changes) == ["TC"] and set(tc_changes["TC"]["properties"]) == {"config", "code"}
    assert set(tc_changes["TC"]["values"]) == {"code"}
    graphics = changes.pop("graphics")
    assert [g["text"] for g in graphics["removed"]] == ["Note one"] and [g["text"] for g in graphics["added"]] == ["Note two"]
    assert changes == {}, changes   # nothing else moved

    plug = next(c for c in after["components"] if c["name"] == "PLUG")
    assert plug["properties"]["Greeting"] == "hi" and "Tests~Minimal Plugin" in plug["properties"]["plugin_source"]


@pytest.mark.skipif(not INSTALLS, reason="Q-SYS Designer is not installed")
def test_edit_refuses_without_writing(tmp_path):
    base = tmp_path / "base.qsys"
    designs.build(_small_spec(), str(base))
    out = tmp_path / "edited.qsys"
    for kwargs, message in (({"add": [{"name": "X", "class": "gain", "page": "Main"}], "wire": [["X.out.1", "DST.in.1"]]}, "already has a wire"),
                            ({"graphics": [{"page": "Main", "match": "no such text", "text": "x"}]}, "need exactly one")):
        with pytest.raises(Exception, match=message):
            designs.edit(str(base), str(out), **kwargs)
        assert not out.exists()


@pytest.mark.skipif(not INSTALLS, reason="Q-SYS Designer is not installed")
def test_build_places_a_plugin_from_source(tmp_path):
    spec = {"core": {"model": "Core 8 Flex"}, "pages": ["Main"],
            "components": [{"name": "PLUG", "plugin_file": str(PLUGIN), "x": 0, "y": 0, "properties": {"Greeting": "hey"}}]}
    out = tmp_path / "plugin.qsys"
    designs.build(spec, str(out))
    plug = designs.read(str(out))["components"][0]
    assert plug["class"].startswith("%PLUGIN%_qsys-designer-mcp.tests.minimal") and plug["properties"]["Greeting"] == "hey"


@pytest.mark.skipif(not INSTALLS, reason="Q-SYS Designer is not installed")
def test_read_returns_numbers_for_display_values_and_the_global_bank(tmp_path):
    spec = {"core": {"model": "Core 8 Flex"}, "pages": ["Main"],
            "components": [{"name": "HP", "class": "filter_highpass", "x": 0, "y": 0, "values": {"frequency": 70}}]}
    out = tmp_path / "values.qsys"
    designs.build(spec, str(out))
    d = designs.read(str(out))
    freq = next(c for c in d["components"] if c["name"] == "HP")["values"]["frequency"]
    assert freq["value"] == pytest.approx(70) and 0 < freq["position"] < 1
    assert all("value" in v and "position" in v for c in d["components"] for v in c["values"].values() if "string" in v)
    banks = d["snapshots"]
    assert len(banks) == 1 and banks[0]["global"] and banks[0]["count"] == 4 and banks[0]["components"] == []
