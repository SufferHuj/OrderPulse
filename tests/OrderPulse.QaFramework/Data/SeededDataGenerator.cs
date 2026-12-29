using System.Security.Cryptography;
using System.Text;
using Bogus;
using OrderPulse.QaFramework.Contracts;

namespace OrderPulse.QaFramework.Data;

public sealed class SeededDataGenerator
{
    public int GlobalSeed { get; }
    public int SubSeed { get; }
    public string TestScope { get; }

    private readonly Faker _faker;
    private int _sequence;

    public SeededDataGenerator(int globalSeed, string testScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(testScope);
        GlobalSeed = globalSeed;
        TestScope = testScope;
        SubSeed = DeriveSubSeed(globalSeed, testScope);
        _faker = new Faker("en")
        {
            Random = new Randomizer(SubSeed)
        };
    }

    public static int DeriveSubSeed(int globalSeed, string testScope)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{globalSeed}:{testScope}"));
        var value = BitConverter.ToInt32(bytes, 0) & int.MaxValue;
        return value == 0 ? 1 : value;
    }

    public QaRegisterRequest NextUserCredentials(string prefix = "qa")
    {
        var seq = Interlocked.Increment(ref _sequence);
        var token = _faker.Random.AlphaNumeric(8).ToLowerInvariant();
        var email = $"{prefix}.{SubSeed:x8}.{seq}.{token}@orderpulse.test";
        var password = $"Qa!{_faker.Random.AlphaNumeric(10)}#9";
        return new QaRegisterRequest(email, password);
    }

    public QaCreateProductRequest NextProduct(
        string currency = "RUB",
        int initialStock = 25,
        decimal? fixedPrice = null)
    {
        var seq = Interlocked.Increment(ref _sequence);
        var code = _faker.Random.AlphaNumeric(6).ToUpperInvariant();
        var sku = $"SKU-{SubSeed % 10000:D4}-{seq:D2}-{code}";
        var name = $"{_faker.Commerce.ProductAdjective()} {_faker.Commerce.Product()} {code}";
        var price = fixedPrice ?? Math.Round(_faker.Random.Decimal(150m, 9500m), 2);
        return new QaCreateProductRequest(sku, name, price, currency, initialStock);
    }

    public string NextIdempotencyKey(string prefix = "idem")
    {
        var seq = Interlocked.Increment(ref _sequence);
        return $"{prefix}-{SubSeed:x8}-{seq}-{_faker.Random.AlphaNumeric(10).ToLowerInvariant()}";
    }
}
