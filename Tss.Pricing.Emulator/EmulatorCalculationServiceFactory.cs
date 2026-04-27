using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tss.Pricing.Shared;

namespace Tss.Pricing.Emulator;

/// <summary>
/// Development-time installer для эмулятора.
/// Подключает эмулятор как обычный pricing-плагин через тот же DI-контракт,
/// что и реальная внешняя calculation-service assembly.
/// </summary>
public sealed class EmulatorCalculationServiceInstaller : ICalculationServiceInstaller
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<ICalculationServiceFactory, EmulatorCalculationServiceFactory>();
    }
}

/// <summary>
/// Фабрика эмулятора, создающая расчетный сервис на указанную дату оценки.
/// Логирование оставлено намеренно подробным, чтобы в dev/test-сценариях было проще
/// видеть жизненный цикл плагина и момент создания очередного расчета.
/// </summary>
public sealed class EmulatorCalculationServiceFactory(
    ILogger<EmulatorCalculationServiceFactory> logger,
    ILoggerFactory loggerFactory) : ICalculationServiceFactory
{
    public ICalculationService CreateCalculationService(DateOnly valuationDate)
    {
        logger.LogInformation("Creating emulator calculation service for valuation date {ValuationDate}.", valuationDate);
        return new EmulatorCalculationService(
            valuationDate,
            loggerFactory.CreateLogger<EmulatorCalculationService>(),
            loggerFactory.CreateLogger<EmulatorMarketDataSnapshot>());
    }
}

/// <summary>
/// Простая детерминированная реализация calculation-service для локальной разработки и тестов.
/// Она не пытается моделировать реальную финансовую математику, а дает предсказуемые результаты,
/// достаточные для проверки transport, mapping и orchestration кода вокруг нее.
/// </summary>
internal sealed class EmulatorCalculationService(
    DateOnly valuationDate,
    ILogger<EmulatorCalculationService> logger,
    ILogger<EmulatorMarketDataSnapshot> marketDataSnapshotLogger) : ICalculationService
{
    private bool _disposed;

    public DateOnly ValuationDate { get; } = valuationDate;

    public PricingResult Price(Product product, IMarketDataSnapshot marketDataSnapshot, params Scenario[] scenarios)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (product is not ProductFxOtcOptionDeal deal)
        {
            throw new InvalidOperationException($"Unsupported product type '{product.GetType().Name}'.");
        }

        if (marketDataSnapshot is not EmulatorMarketDataSnapshot snapshot)
        {
            throw new InvalidOperationException("Unsupported market data snapshot implementation.");
        }

        if (string.Equals(deal.OptionType, "BusinessError", StringComparison.OrdinalIgnoreCase))
        {
            // Специальный управляющий кейс для тестов:
            // эмулятор возвращает бизнес-ошибку через PricingResult.Error, а не исключение.
            logger.LogWarning("Emulator rejected deal {DealId} as a business error.", deal.Id);
            return new PricingResult
            {
                Error = new PricingError
                {
                    Code = "calculation_rejected",
                    Message = $"Emulator rejected deal '{deal.Id}' as a calculation business error.",
                    IsTransient = false
                }
            };
        }

        var requestedScenarios = scenarios.Length == 0
            ? [new Scenario { Name = "default" }]
            : scenarios;
        var scenarioResults = new SortedList<string, ScenarioPricingResult>(StringComparer.Ordinal);

        // Базовая "цена" строится из нескольких входных чисел.
        // Формула намеренно простая и детерминированная: она нужна не для реалистичной оценки,
        // а чтобы тесты легко предсказывали ответ и замечали регрессии в wiring/mapping.
        var basePrice = ComputeBasePrice(deal, snapshot.MarketData);

        for (var index = 0; index < requestedScenarios.Length; index++)
        {
            var scenario = requestedScenarios[index];
            scenarioResults[scenario.Name] = scenario.Mode switch
            {
                // Для NPV каждый следующий сценарий чуть сдвигает значение,
                // чтобы ответы по нескольким сценариям были различимы.
                ScenarioCalculationMode.NPV => new ScenarioPricingResult
                {
                    Mode = ScenarioCalculationMode.NPV,
                    NPV = new NPVResult
                    {
                        NPV = Math.Round(basePrice + (index * 0.5d), 6)
                    }
                },
                // Для Greeks возвращаем небольшой, но стабильный набор метрик.
                // Значения также немного зависят от индекса сценария, чтобы было проще
                // отслеживать корректное сопоставление scenario -> result.
                ScenarioCalculationMode.Greeks => new ScenarioPricingResult
                {
                    Mode = ScenarioCalculationMode.Greeks,
                    Greeks = new GreeksResult
                    {
                        Values = new SortedList<string, double>(
                            new Dictionary<string, double>
                            {
                                ["Delta"] = Math.Round(basePrice / 100d + index, 6),
                                ["Gamma"] = Math.Round(basePrice / 10000d + (index * 0.01d), 6)
                            },
                            StringComparer.Ordinal)
                    }
                },
                _ => throw new InvalidOperationException($"Scenario mode '{scenario.Mode}' is not supported.")
            };
        }

        logger.LogInformation(
            "Emulator priced deal {DealId} for valuation date {ValuationDate} with {ScenarioCount} scenarios.",
            deal.Id,
            ValuationDate,
            requestedScenarios.Length);
        return new PricingResult
        {
            ScenarioResults = scenarioResults
        };
    }

    public IMarketDataSnapshot CreateMarketDataSnapshot(MarketDataCollection marketDataCollection)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        logger.LogDebug("Requesting creation of emulator market data snapshot.");
        return new EmulatorMarketDataSnapshot(
            marketDataCollection,
            logger: marketDataSnapshotLogger);
    }

    public void Dispose()
    {
        _disposed = true;
        logger.LogDebug("Disposed emulator calculation service for valuation date {ValuationDate}.", ValuationDate);
    }

    private static double ComputeBasePrice(ProductFxOtcOptionDeal deal, MarketDataCollection marketData)
    {
        // Эмулятор не хранит сложную модель рынка.
        // Вместо этого он агрегирует часть входных данных в одно число, чтобы ответ зависел
        // и от сделки, и от market data, но при этом оставался полностью прозрачным.
        var curveContribution = marketData.Curves?.SelectMany(static curve => curve.Points).Sum(static point => point.Rate) ?? 0d;
        var volatilityContribution = marketData.Volatilities?.SelectMany(static surface => surface.Vols).Sum(static point => point.ATM) ?? 0d;

        return deal.Strike + (curveContribution * 100d) + (volatilityContribution / 10d);
    }
}

/// <summary>
/// Простейший immutable snapshot для эмулятора.
/// На входе market data клонируются, чтобы последующие изменения исходной коллекции
/// не влияли на уже созданный snapshot.
/// Snapshot тоже логирует свой жизненный цикл, потому что корректное создание и освобождение
/// snapshot является важной частью контракта calculation-service.
/// </summary>
internal sealed class EmulatorMarketDataSnapshot : IMarketDataSnapshot
{
    private static int _nextSnapshotId;
    private readonly ILogger _logger;
    private readonly int _snapshotId;

    public EmulatorMarketDataSnapshot(MarketDataCollection marketData, ILogger logger)
    {
        _logger = logger;
        _snapshotId = Interlocked.Increment(ref _nextSnapshotId);
        MarketData = Clone(marketData);
        _logger.LogDebug("Created emulator market data snapshot {SnapshotId}.", _snapshotId);
    }

    public MarketDataCollection MarketData { get; }

    public bool Equals(IMarketDataSnapshot? other)
    {
        // Для test/dev сценариев этого достаточно:
        // сравниваем снапшоты по сериализованному содержимому, а не вводим отдельный deep comparer.
        var equals = other is EmulatorMarketDataSnapshot snapshot
            && string.Equals(
                System.Text.Json.JsonSerializer.Serialize(MarketData),
                System.Text.Json.JsonSerializer.Serialize(snapshot.MarketData),
                StringComparison.Ordinal);

        _logger.LogDebug(
            "Compared emulator market data snapshot {SnapshotId} with {OtherSnapshotType}. Result: {Equals}.",
            _snapshotId,
            other?.GetType().Name ?? "<null>",
            equals);
        return equals;
    }

    public void Dispose()
    {
        _logger.LogDebug("Disposed emulator market data snapshot {SnapshotId}.", _snapshotId);
    }

    public override bool Equals(object? obj)
    {
        return obj is IMarketDataSnapshot snapshot && Equals(snapshot);
    }

    public override int GetHashCode()
    {
        return System.Text.Json.JsonSerializer.Serialize(MarketData).GetHashCode(StringComparison.Ordinal);
    }

    private static MarketDataCollection Clone(MarketDataCollection marketData)
    {
        return new MarketDataCollection
        {
            // Делаем поверхностное копирование записей и глубокую копию массивов точек,
            // чтобы snapshot был независим от исходного request payload.
            Curves = marketData.Curves?
                .Select(static curve => curve with { Points = curve.Points.ToArray() })
                .ToArray(),
            Volatilities = marketData.Volatilities?
                .Select(static surface => surface with { Vols = surface.Vols.ToArray() })
                .ToArray()
        };
    }
}
