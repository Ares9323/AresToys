using AresToys.App.Services;
using Xunit;

namespace AresToys.App.Tests;

public class AutostartServiceTests
{
    private const string TaskXml = """
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <Principals>
            <Principal id="Author">
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Actions Context="Author">
            <Exec>
              <Command>D:\Old &amp; Moved\AresToys.exe</Command>
            </Exec>
          </Actions>
        </Task>
        """;

    [Fact]
    public void ReadElement_ReturnsDecodedValues()
    {
        Assert.Equal(@"D:\Old & Moved\AresToys.exe", AutostartService.ReadElement(TaskXml, "Command"));
        Assert.Equal("HighestAvailable", AutostartService.ReadElement(TaskXml, "RunLevel"));
    }

    [Fact]
    public void ReadElement_MissingElement_ReturnsNull()
    {
        Assert.Null(AutostartService.ReadElement(TaskXml, "WorkingDirectory"));
    }
}
