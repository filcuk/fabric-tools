using System.Text.Json.Nodes;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Tests;

/// <summary><c>--parameter name[:type]=value</c> parsing.</summary>
public class ItemJobParametersTests
{
    [Fact]
    public void ParsesNamesTypesAndValues()
    {
        Assert.Equal(
            [
                new JobParameter("env", null, "prod"),
                new JobParameter("n", "int", " 5"),
                new JobParameter("q", null, "a=b,c"),
                new JobParameter("ns:key", "string", "x"),
                new JobParameter("empty", null, string.Empty),
                new JobParameter("flag", "bool", "True"),
            ],
            ItemJobParameters.Parse(["env=prod", "n:INT= 5", "q=a=b,c", "ns:key:string=x", "empty=", " flag : bool =True"]));
        Assert.Empty(ItemJobParameters.Parse(null));
    }

    [Theory]
    [InlineData("noequals", "--parameter 'noequals' must look like name=value or name:type=value.")]
    [InlineData("=x", "--parameter '=x' has no name.")]
    [InlineData(":int=5", "--parameter ':int=5' has no name.")]
    [InlineData("a:date=1", "--parameter a: unknown type 'date'; use one of string, int, float, bool.")]
    [InlineData("a:int=1.5", "--parameter a: '1.5' is not a valid int.")]
    [InlineData("a:float=nan", "--parameter a: 'nan' is not a valid float.")]
    [InlineData("a:bool=yes", "--parameter a: 'yes' is not a valid bool.")]
    public void RejectsBadValues(string value, string message) =>
        Assert.Equal(message, Assert.Throws<ParseException>(() => ItemJobParameters.Parse([value])).Message);

    [Fact]
    public void RejectsDuplicateNames() =>
        Assert.Equal(
            "--parameter a is given more than once.",
            Assert.Throws<ParseException>(() => ItemJobParameters.Parse(["a=1", "a:int=2"])).Message);

    [Fact]
    public void TypedValuesUseInvariantCulture()
    {
        var p = new JobParameter("x", null, "1.25");
        Assert.Equal("1.25", ItemJobParameters.TypedValue(p, "float").ToJsonString());
        Assert.Equal("\"1.25\"", ItemJobParameters.TypedValue(p, "string").ToJsonString());
        Assert.Equal("-3", ItemJobParameters.TypedValue(p with { Raw = "-3" }, "int").ToJsonString());
        Assert.Equal("false", ItemJobParameters.TypedValue(p with { Raw = "FALSE" }, "bool").ToJsonString());
        Assert.IsAssignableFrom<JsonValue>(ItemJobParameters.TypedValue(p, "string"));
    }

    [Fact]
    public void DisplayListsRawValues() =>
        Assert.Equal("a=1, b=x y", ItemJobParameters.Display([new("a", "int", "1"), new("b", null, "x y")]));
}
