using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [DataTestMethod]
    [DataRow(@"java.exe -Dcatalina.base=D:\Apps\site start", @"D:\Apps\site")]
    [DataRow(@"java.exe -Dcatalina.base=D:\Apps\SITE", @"D:\Apps\site\")]
    [DataRow(@"java.exe -Dcatalina.base=""D:\Apps\my site"" start", @"D:\Apps\my site")]
    [DataRow(@"""D:\Java 8\bin\java.exe"" ""-Dcatalina.base=D:\Apps\my site""", @"D:\Apps\my site")]
    [DataRow("java.exe\t\"-Dcatalina.base=D:\\Apps\\site\"\tstart", @"D:\Apps\site")]
    public void TomcatRecognizesStandaloneJavaBaseArgument(string commandLine, string instance)
    {
        Assert.IsTrue(TomcatProductInstanceManager.ContainsJavaOptionPath(commandLine, "-Dcatalina.base", instance));
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow(@"java.exe -Dcatalina.home=D:\Apps\site start")]
    [DataRow(@"java.exe -Dcatalina.base=D:\Apps\site2 start")]
    [DataRow(@"java.exe ""-Dcatalina.base=D:\Apps\site copy"" start")]
    [DataRow(@"java.exe -Dcatalina.base=""D:\Apps\site""-copy start")]
    [DataRow(@"java.exe -Dmessage=-Dcatalina.base=D:\Apps\site start")]
    [DataRow(@"java.exe ""-Dmessage=Other -Dcatalina.base=D:\Apps\site more"" start")]
    [DataRow("java.exe -Dmessage=\"Example \\\" -Dcatalina.base=D:\\Apps\\site more\" start")]
    public void TomcatIgnoresSimilarPathsAndOptionTextInsideOtherArguments(string commandLine)
    {
        Assert.IsFalse(TomcatProductInstanceManager.ContainsJavaOptionPath(commandLine, "-Dcatalina.base", @"D:\Apps\site"));
    }
}
