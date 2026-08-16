using Jab.ViewModelFactory;
using Xunit;

namespace Jab.ViewModelFactory.Tests;

public class FactoryNamingTests
{
    [Theory]
    [InlineData("Create{ViewModel}", "MainViewModel", "CreateMainViewModel")]
    [InlineData("Make{ViewModel}", "DetailViewModel", "MakeDetailViewModel")]
    [InlineData("{ViewModel}Factory", "FooViewModel", "FooViewModelFactory")]
    [InlineData("", "MainViewModel", "CreateMainViewModel")]
    public void FormatFactoryName_AppliesPlaceholders(string format, string vm, string expected)
        => Assert.Equal(expected, FactoryNaming.FormatFactoryName(format, vm));

    [Fact]
    public void CreateFactoryName_DefaultFormat()
        => Assert.Equal("CreateMainViewModel", FactoryNaming.CreateFactoryName("MainViewModel"));

    [Theory]
    [InlineData("123{ViewModel}")]
    [InlineData("class")]
    [InlineData("Create-{ViewModel}")]
    public void FormatFactoryName_InvalidIdentifierFallsBack(string format)
        => Assert.Equal("CreateMainViewModel", FactoryNaming.FormatFactoryName(format, "MainViewModel"));
}
