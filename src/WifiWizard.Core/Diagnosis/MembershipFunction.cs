namespace WifiWizard.Core.Diagnosis;

/// <summary>Функция принадлежности: значение признака → степень от 0 до 1.</summary>
public abstract class MembershipFunction
{
    public abstract double Degree(double x);
}

/// <summary>1 при x ≤ a, линейно до 0 при x = b, 0 при x ≥ b (слабый сигнал).</summary>
public sealed class LinearDecreasing(double a, double b) : MembershipFunction
{
    public double A => a;
    public double B => b;
    public override double Degree(double x) => x <= a ? 1 : x >= b ? 0 : (b - x) / (b - a);
}

/// <summary>0 при x ≤ a, линейно до 1 при x = b, 1 при x ≥ b (частые обрывы).</summary>
public sealed class LinearIncreasing(double a, double b) : MembershipFunction
{
    public double A => a;
    public double B => b;
    public override double Degree(double x) => x <= a ? 0 : x >= b ? 1 : (x - a) / (b - a);
}

/// <summary>Дополнение до 1 (достаточный сигнал).</summary>
public sealed class Complement(MembershipFunction inner) : MembershipFunction
{
    public MembershipFunction Inner => inner;
    public override double Degree(double x) => 1 - inner.Degree(x);
}

public sealed record Term(string Name, MembershipFunction Function);

public sealed record LinguisticVariable(string FeatureCode, string Name, string Unit, IReadOnlyList<Term> Terms);
