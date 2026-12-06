using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests;

/// <summary>
/// Визначення колекції <c>SqlServer</c> для інтеграційних тестів.
/// </summary>
/// <remarks>
/// ⚠ У пакеті цього визначення немає (<c>Q-019</c>), хоча десять тестових
/// класів позначені <c>[Collection("SqlServer")]</c> і приймають
/// <see cref="SqlServerFixture"/> у конструкторі. Без визначення в **цій самій**
/// збірці xUnit не може підставити фікстуру, а аналізатор дає <c>xUnit1041</c>.
/// Один контейнер SQL Server на всю збірку — інакше кожен клас піднімав би
/// власний, і прогін інтеграційних тестів став би непідйомним за часом.
/// <para>
/// ⛔ <c>DisableParallelization = true</c> (b49): <see cref="SqlClientCommandCounter"/> рахує команди ВСЬОГО
/// процесу, а класи Persistence без цієї колекції (EF-інтеграційні, фонові) xUnit ганяє паралельно з нею —
/// тести з точним числом команд («очікували 1, бачимо 14») були детерміновано червоні у частині 2 поділу
/// core-persistence. Колекція з вимкненою паралельністю стартує ПІСЛЯ всіх паралельних і виконується сама:
/// лічильник бачить лише свій тест. Обрано замість фільтра лічильника за з'єднанням, бо ~40 класів-лічильників
/// не треба переписувати, а втрата — лише втрата перекриття цієї колекції з рештою (вона й так була послідовна).
/// </para>
/// </remarks>
[CollectionDefinition("SqlServer", DisableParallelization = true)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
}
