using Microsoft.Extensions.DependencyInjection;

namespace Tss.Pricing.Shared;

/// <summary>
/// Контракт ранней интеграции pricing-плагина с host DI-контейнером.
/// Реализация находится во внешней assembly и вызывается loader'ом сразу после ее загрузки.
/// Через installer плагин обязан зарегистрировать <see cref="ICalculationServiceFactory"/>
/// и все собственные зависимости.
/// </summary>
public interface ICalculationServiceInstaller
{
    /// <summary>
    /// Регистрирует сервисы плагина в общем контейнере приложения.
    /// </summary>
    void ConfigureServices(IServiceCollection services);
}

/// <summary>
/// Фабрика расчётных сервисов.
/// Создаёт отдельный экземпляр <see cref="ICalculationService"/> для конкретной даты оценки.
/// Сам factory живет в DI, а жизненный цикл создаваемого сервиса контролирует вызывающая сторона.
/// </summary>
public interface ICalculationServiceFactory
{
    ICalculationService CreateCalculationService(DateOnly valuationDate);
}

/// <summary>
/// Синхронный адаптер к внешнему calculation-service.
/// Один экземпляр соответствует одному расчетному контексту и должен освобождаться после использования.
/// </summary>
public interface ICalculationService : IDisposable
{
    /// <summary>
    /// Дата оценки, для которой был создан сервис.
    /// </summary>
    DateOnly ValuationDate { get; }

    /// <summary>
    /// Выполняет расчет продукта на переданном market data snapshot и наборе сценариев.
    /// При бизнес-ошибке сервис должен по возможности вернуть <see cref="PricingResult.Error"/>,
    /// а не выбрасывать исключение. Исключения остаются только как защитный механизм для
    /// инфраструктурных и неожиданных ошибок.
    /// </summary>
    PricingResult Price(Product product, IMarketDataSnapshot marketDataSnapshot, params Scenario[] scenarios);

    /// <summary>
    /// Создаёт снимок market data, который может быть оптимизирован под внутренний формат calculation-service.
    /// Snapshot также участвует в управлении ресурсами и должен быть освобожден вызывающей стороной.
    /// </summary>
    IMarketDataSnapshot CreateMarketDataSnapshot(MarketDataCollection marketDataCollection);
}

/// <summary>
/// Подготовленный снимок рыночных данных в формате, удобном для конкретной реализации calculation-service.
/// Контракт поддерживает сравнение, чтобы тесты и инфраструктура могли проверять эквивалентность снапшотов.
/// </summary>
public interface IMarketDataSnapshot : IEquatable<IMarketDataSnapshot>, IDisposable
{
}

/// <summary>
/// Базовый тип продукта, который отправляется в calculation-service.
/// Конкретный подтип определяется наследником, а <see cref="ProductType"/> используется
/// как явный идентификатор вида сделки в межмодульном контракте.
/// </summary>
public abstract class Product
{
    public string ProductType { get; protected init; } = string.Empty;

    /// <summary>
    /// Внутренний идентификатор сделки в рамках конкретного запроса или внешней системы.
    /// </summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>
    /// Глобальный бизнес-идентификатор сделки.
    /// Может использоваться внешними системами для корреляции между своими доменами.
    /// </summary>
    public string GlobalRefId { get; init; } = string.Empty;
}

/// <summary>
/// Единственный поддерживаемый сейчас тип продукта для FX OTC option deal.
/// Формат контракта расширяемый: новые типы продуктов добавляются новыми наследниками <see cref="Product"/>.
/// </summary>
public sealed class ProductFxOtcOptionDeal : Product
{
    public ProductFxOtcOptionDeal()
    {
        ProductType = "FxOtcOptionDeal";
    }

    public string UnderlyingIdentifier { get; init; } = string.Empty;

    public string OptionType { get; init; } = string.Empty;

    public string PaymentCurrency { get; init; } = string.Empty;

    public DateOnly ExpiryDate { get; init; }

    public string SettlementCalendar { get; init; } = string.Empty;

    public string SettlementDateOrLag { get; init; } = string.Empty;

    public double Strike { get; init; }
}

/// <summary>
/// Итог расчета по одному запросу calculation-service.
/// В обычном случае содержит набор результатов по сценариям.
/// При бизнес-ошибке вместо этого заполняется <see cref="Error"/>.
/// </summary>
public class PricingResult
{
    public SortedList<string, ScenarioPricingResult> ScenarioResults { get; init; } = new(StringComparer.Ordinal);

    public PricingError? Error { get; init; }
}

/// <summary>
/// Результат расчета по одному сценарию.
/// Конкретный payload зависит от выбранного режима расчета.
/// </summary>
public sealed class ScenarioPricingResult
{
    public ScenarioCalculationMode Mode { get; init; } = ScenarioCalculationMode.NPV;

    public NPVResult? NPV { get; init; }

    public GreeksResult? Greeks { get; init; }
}

/// <summary>
/// Результат в режиме расчета NPV.
/// </summary>
public sealed class NPVResult
{
    public double NPV { get; init; }
}

/// <summary>
/// Результат в режиме расчета Greeks.
/// Хранит произвольный словарь значений по имени грека.
/// </summary>
public sealed class GreeksResult
{
    public SortedList<string, double> Values { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Бизнес-ошибка, которую calculation-service смог сформулировать без выброса исключения.
/// Такой результат должен быть преобразован сервисом верхнего уровня в понятный клиентский <c>ErrorInfo</c>.
/// </summary>
public sealed class PricingError
{
    public string Code { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public bool IsTransient { get; init; }
}

/// <summary>
/// Описание сценария, который нужно посчитать.
/// </summary>
public record Scenario
{
    public required string Name { get; init; }

    public ScenarioCalculationMode Mode { get; init; } = ScenarioCalculationMode.NPV;
}

/// <summary>
/// Режим расчета сценария.
/// </summary>
public enum ScenarioCalculationMode
{
    NPV,
    Greeks
}

/// <summary>
/// Контейнер для inline market data, передаваемых в calculation-service.
/// В текущем прототипе набор ограничен кривыми и volatility surfaces.
/// </summary>
public record MarketDataCollection
{
    public Curve[]? Curves { get; init; }

    public VolatilitySurface[]? Volatilities { get; init; }
}

/// <summary>
/// Процентная или иная кривая, заданная набором точек и метаданными интерполяции.
/// </summary>
public sealed record Curve
{
    public required DateOnly ValueDate { get; init; }

    public required string Currency { get; init; }

    public required string Calendar { get; init; }

    public required string DaycountConvention { get; init; }

    public required string InterpolationMethod { get; init; }

    public required string Identifier { get; init; }

    public required string InterpolationCoordinates { get; init; }

    public required CurvePoint[] Points { get; init; }
}

/// <summary>
/// Одна точка кривой.
/// </summary>
public readonly record struct CurvePoint
{
    public required DateOnly Date { get; init; }

    public required double Rate { get; init; }
}

/// <summary>
/// Поверхность волатильности с набором quoted vol points.
/// </summary>
public sealed record VolatilitySurface
{
    public required DateOnly ValuationDate { get; init; }

    public required string Identifier { get; init; }

    public required string QuotationDayCountConvention { get; init; }

    public required string QuotationCalendar { get; init; }

    public required double QuotationSpotRiskThreshold { get; init; }

    public required VolPoint[] Vols { get; init; }
}

/// <summary>
/// Одна точка поверхности волатильности.
/// Значения хранятся в том виде, в котором их ожидает calculation-service.
/// </summary>
public readonly record struct VolPoint
{
    public required DateOnly Date { get; init; }

    public required double ATM { get; init; }

    public required double BF10 { get; init; }

    public required double BF25 { get; init; }

    public required double RR10 { get; init; }

    public required double RR25 { get; init; }
}
