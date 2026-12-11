-- A minimal Q-SYS plugin for the tests: one property, one button, one text readout.
PluginInfo = {
    Name = "Tests~Minimal Plugin",
    Version = "1.0.0",
    Id = "qsys-designer-mcp.tests.minimal",
    Description = "Used by the integration tests to place a plugin from its source.",
    Author = "qsys-designer-mcp tests",
}

function GetColor(props) return { 90, 90, 90 } end
function GetPrettyName(props) return "Minimal Plugin" end

function GetProperties()
    return { { Name = "Greeting", Type = "string", Value = "hello" } }
end

function GetControls(props)
    return {
        { Name = "Press", ControlType = "Button", ButtonType = "Trigger", PinStyle = "Input", UserPin = true },
        { Name = "Readout", ControlType = "Text", PinStyle = "Output", UserPin = true },
    }
end

function GetControlLayout(props)
    return {
        Press = { Style = "Button", Position = { 10, 10 }, Size = { 80, 24 } },
        Readout = { Style = "Text", Position = { 10, 40 }, Size = { 160, 20 } },
    }, {}
end

if Controls then
    Controls.Press.EventHandler = function()
        Controls.Readout.String = Properties["Greeting"].Value
    end
end
