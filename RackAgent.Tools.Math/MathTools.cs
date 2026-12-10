using System.ComponentModel;
using System.Globalization;
using RackAgent.Abstractions;
using Microsoft.Extensions.AI;

namespace RackAgent.Tools;

public sealed class MathTools : IToolProvider
{
    public IEnumerable<AIFunction> CreateTools()
    {
        yield return AIFunctionFactory.Create(Add, "add");
        yield return AIFunctionFactory.Create(Subtract, "subtract");
        yield return AIFunctionFactory.Create(Multiply, "multiply");
        yield return AIFunctionFactory.Create(Divide, "divide");
    }

    [Description("将两个数相加")]
    static string Add(
        [Description("第一个加数")] double a,
        [Description("第二个加数")] double b)
        => (a + b).ToString(CultureInfo.InvariantCulture);

    [Description("从第一个数中减去第二个数")]
    static string Subtract(
        [Description("被减数")] double a,
        [Description("减数")] double b)
        => (a - b).ToString(CultureInfo.InvariantCulture);

    [Description("将两个数相乘")]
    static string Multiply(
        [Description("第一个因数")] double a,
        [Description("第二个因数")] double b)
        => (a * b).ToString(CultureInfo.InvariantCulture);

    [Description("将第一个数除以第二个数")]
    static string Divide(
        [Description("被除数")] double a,
        [Description("除数")] double b)
    {
        if (b == 0)
        {
            return "除数不能为零。";
        }

        return (a / b).ToString(CultureInfo.InvariantCulture);
    }
}
