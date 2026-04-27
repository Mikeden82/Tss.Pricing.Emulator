# Tss.Pricing.Shared

`Tss.Pricing.Shared` содержит публичные контракты для подключаемой библиотеки расчётов, которую загружает `tss-pricing`.

Пакет нужен авторам calculation-service plugin assembly: plugin должен ссылаться на эти типы, экспортировать ровно одну не-abstract реализацию `ICalculationServiceInstaller` и через неё зарегистрировать `ICalculationServiceFactory` и все свои зависимости в DI.

## Основные контракты

- `ICalculationServiceInstaller` подключает plugin к host DI через `ConfigureServices(IServiceCollection services)`.
- `ICalculationServiceFactory` создаёт `ICalculationService` для конкретной даты оценки.
- `ICalculationService` создаёт `IMarketDataSnapshot` и выполняет синхронный расчёт через `Price(...)`.
- `IMarketDataSnapshot` представляет подготовленный снимок рыночных данных и должен освобождать свои ресурсы через `Dispose()`.
- `ProductFxOtcOptionDeal` описывает поддерживаемый продукт `FxOtcOptionDeal`.
- `Scenario` задаёт, что нужно посчитать: `NPV` по умолчанию или `Greeks`.
- `PricingResult` возвращает либо результаты по сценариям, либо бизнес-ошибку через `PricingError`.

## Жизненный цикл вызова

Runtime `tss-pricing` загружает plugin assembly, находит одну реализацию `ICalculationServiceInstaller` и вызывает `ConfigureServices(...)` до построения основного контейнера.

Для каждого pricing request runtime:

1. Получает `valuationDate`, который runtime определил из запроса, metadata сообщения или clock fallback.
2. Создаёт новый `IServiceScope`.
3. Получает `ICalculationServiceFactory` из `scope.ServiceProvider`.
4. Вызывает `CreateCalculationService(valuationDate)`.
5. Создаёт `IMarketDataSnapshot` через `CreateMarketDataSnapshot(...)`.
6. Вызывает блокирующий `Price(product, marketDataSnapshot, scenarios)`.
7. Освобождает `IMarketDataSnapshot`, `ICalculationService` и `IServiceScope`.

`Price(...)` является синхронным API. Runtime вызывает его асинхронно на своей стороне, но plugin не должен возвращать `Task`.

## Scenario и результаты

`Scenario.Mode` определяет модель результата:

- `ScenarioCalculationMode.NPV`: вернуть `ScenarioPricingResult.NPV`.
- `ScenarioCalculationMode.Greeks`: вернуть `ScenarioPricingResult.Greeks`.

Если сценарии во входном запросе не заданы, runtime создаёт один сценарий:

```csharp
new Scenario
{
    Name = "default",
    Mode = ScenarioCalculationMode.NPV
}
```

`NPV` пишется заглавными буквами во всех публичных именах, потому что это аббревиатура.

Пример результата:

```csharp
return new PricingResult
{
    ScenarioResults = new SortedList<string, ScenarioPricingResult>(
        new Dictionary<string, ScenarioPricingResult>
        {
            ["base"] = new()
            {
                Mode = ScenarioCalculationMode.NPV,
                NPV = new NPVResult
                {
                    NPV = 123.45
                }
            },
            ["risk"] = new()
            {
                Mode = ScenarioCalculationMode.Greeks,
                Greeks = new GreeksResult
                {
                    Values = new SortedList<string, double>(
                        new Dictionary<string, double>
                        {
                            ["Delta"] = 0.72,
                            ["Gamma"] = 0.03
                        },
                        StringComparer.Ordinal)
                }
            }
        },
        StringComparer.Ordinal)
};
```

## Ошибки расчёта

Если расчёт не может вернуть бизнес-результат, plugin должен вернуть `PricingResult.Error`, а не бросать исключение:

```csharp
return new PricingResult
{
    Error = new PricingError
    {
        Code = "calculation_rejected",
        Message = "Deal failed calculation validation.",
        IsTransient = false
    }
};
```

Исключения стоит оставлять для непредвиденных технических сбоев. Runtime всё равно перехватывает исключения как fallback и преобразует их в ошибочный ответ.

## Минимальный пример plugin installer

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tss.Pricing.Shared;

public sealed class CalculationServiceInstaller : ICalculationServiceInstaller
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<ICalculationServiceFactory, CalculationServiceFactory>();
    }
}

public sealed class CalculationServiceFactory(
    ILogger<CalculationServiceFactory> logger,
    ILoggerFactory loggerFactory) : ICalculationServiceFactory
{
    public ICalculationService CreateCalculationService(DateOnly valuationDate)
    {
        logger.LogInformation("Creating calculation service for {ValuationDate}.", valuationDate);
        return new CalculationService(valuationDate, loggerFactory.CreateLogger<CalculationService>());
    }
}

internal sealed class CalculationService(
    DateOnly valuationDate,
    ILogger<CalculationService> logger) : ICalculationService
{
    public DateOnly ValuationDate { get; } = valuationDate;

    public PricingResult Price(Product product, IMarketDataSnapshot marketDataSnapshot, params Scenario[] scenarios)
    {
        var results = new SortedList<string, ScenarioPricingResult>(StringComparer.Ordinal);

        foreach (var scenario in scenarios)
        {
            results[scenario.Name] = scenario.Mode switch
            {
                ScenarioCalculationMode.NPV => new ScenarioPricingResult
                {
                    Mode = ScenarioCalculationMode.NPV,
                    NPV = new NPVResult { NPV = 100.0 }
                },
                ScenarioCalculationMode.Greeks => new ScenarioPricingResult
                {
                    Mode = ScenarioCalculationMode.Greeks,
                    Greeks = new GreeksResult
                    {
                        Values = new SortedList<string, double>(
                            new Dictionary<string, double>
                            {
                                ["Delta"] = 0.5,
                                ["Gamma"] = 0.01
                            },
                            StringComparer.Ordinal)
                    }
                },
                _ => throw new InvalidOperationException($"Unsupported scenario mode '{scenario.Mode}'.")
            };
        }

        logger.LogInformation("Calculated {ScenarioCount} scenarios.", scenarios.Length);
        return new PricingResult { ScenarioResults = results };
    }

    public IMarketDataSnapshot CreateMarketDataSnapshot(MarketDataCollection marketDataCollection)
    {
        return new CalculationMarketDataSnapshot();
    }

    public void Dispose()
    {
    }
}

internal sealed class CalculationMarketDataSnapshot : IMarketDataSnapshot
{
    public bool Equals(IMarketDataSnapshot? other) => ReferenceEquals(this, other);

    public void Dispose()
    {
    }
}
```

`ICalculationServiceInstaller` должен быть обязательной точкой входа plugin assembly. Плагины без installer больше не считаются поддерживаемым форматом подключения.

## Рыночные данные

`MarketDataCollection` содержит:

- `Curve[]? Curves`
- `VolatilitySurface[]? Volatilities`

Runtime определяет дату оценки до вызова plugin. Приоритет источников:

- поле `ValuationDate` в теле `CreatePricingRequest`;
- message header/property `valuationDate`;
- timestamp создания сообщения Artemis;
- текущая UTC-дата для debug/in-process выполнения без Artemis.

Поля дат внутри рыночных данных остаются частью market data contract, но больше не используются как источник `valuationDate` для `CreateCalculationService(...)`.
