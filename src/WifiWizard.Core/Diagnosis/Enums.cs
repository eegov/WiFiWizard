namespace WifiWizard.Core.Diagnosis;

/// <summary>Этап отказа (ТЗ п. 4.3).</summary>
public enum FailureStage { Radio, Certificate, EapUnspecified, IpConfig }

/// <summary>Диагностическая проверка. Порядок членов задаёт порядок при равных оценках (ТЗ п. 4.4).</summary>
public enum DiagnosticCheck { Radio, EapProfile, Account, IpConfig }
