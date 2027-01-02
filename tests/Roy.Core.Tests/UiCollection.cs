namespace Roy.Core.Tests;

/// <summary>
/// Проверки интерфейса выполняются строго по очереди: окна и фокус в headless-режиме
/// общие для всего процесса, поэтому параллельный прогон делал бы результат
/// неустойчивым.
/// </summary>
[CollectionDefinition("ui", DisableParallelization = true)]
public sealed class UiCollection
{
}
