using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using VirtoCommerce.CoreModule.Core.Currency;
using VirtoCommerce.Datatrans.Core;
using VirtoCommerce.Datatrans.Core.Models.External;
using VirtoCommerce.Datatrans.Core.Services;
using VirtoCommerce.Datatrans.Data.Providers;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.PaymentModule.Core.Model;
using VirtoCommerce.PaymentModule.Model.Requests;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.StoreModule.Core.Model;
using Xunit;

namespace VirtoCommerce.Datatrans.Tests;

[Trait("Category", "Unit")]
public class DatatransPaymentMethodProcessTests
{
    private const string TransactionId = "260101120000000001";
    private const string CurrencyCode = "CHF";

    private readonly Mock<IDatatransClient> _clientMock = new();
    private readonly Mock<ICurrencyService> _currencyServiceMock = new();

    public DatatransPaymentMethodProcessTests()
    {
        _currencyServiceMock
            .Setup(x => x.GetAllCurrenciesAsync())
            .ReturnsAsync([new Currency { Code = CurrencyCode, DecimalDigits = 2 }]);

        _clientMock.Setup(x => x.GetSecureFieldsScriptUrl()).Returns("https://pay.sandbox.datatrans.com/upp/payment/js/secure-fields-2.0.0.js");
        _clientMock.Setup(x => x.GetLightboxScriptUrl()).Returns("https://pay.sandbox.datatrans.com/upp/payment/js/datatrans-2.0.0.js");
        _clientMock.Setup(x => x.BuildStartPaymentUri(It.IsAny<string>())).Returns(new Uri("https://pay.sandbox.datatrans.com/v1/start/" + TransactionId));
    }

    [Theory]
    [InlineData("SecureFields")]
    [InlineData("Lightbox")]
    public async Task ProcessPayment_InitializedTransaction_IsReturnedAsOuterId(string paymentMode)
    {
        // Arrange: the caller stores the result's OuterId, so the payment keeps the transaction its initialization created
        var initResponse = new DatatransInitResponse { TransactionId = TransactionId };
        _clientMock.Setup(x => x.InitTransactionAsync(It.IsAny<DatatransInitRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(initResponse);
        _clientMock.Setup(x => x.InitLightboxTransactionAsync(It.IsAny<DatatransInitRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(initResponse);

        var request = CreateRequest();

        // Act
        var result = await CreateMethod(paymentMode).ProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal(TransactionId, result.OuterId);
        Assert.Equal(TransactionId, ((PaymentIn)request.Payment).OuterId);
        Assert.Equal(TransactionId, result.PublicParameters["transactionId"]);
    }

    [Fact]
    public async Task ProcessPayment_FailedInitialization_ReturnsNoOuterId()
    {
        // Arrange
        _clientMock
            .Setup(x => x.InitTransactionAsync(It.IsAny<DatatransInitRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatatransInitResponse { Error = new DatatransError { Message = "error" } });

        // Act
        var result = await CreateMethod("SecureFields").ProcessPaymentAsync(CreateRequest(), TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Null(result.OuterId);
    }

    private DatatransPaymentMethod CreateMethod(string paymentMode)
    {
        var method = new DatatransPaymentMethod(_clientMock.Object, _currencyServiceMock.Object);

        method.Settings = new List<ObjectSettingEntry>
        {
            new(ModuleConstants.Settings.General.PaymentMode) { Value = paymentMode },
            new(ModuleConstants.Settings.General.ReturnUrl) { Value = ModuleConstants.Settings.General.ReturnUrl.DefaultValue },
            new(ModuleConstants.Settings.General.LightboxPaymentMethods),
            new(ModuleConstants.Settings.General.LightboxAutoSettle) { Value = false },
        };

        return method;
    }

    private static ProcessPaymentRequest CreateRequest()
    {
        var payment = new PaymentIn
        {
            Id = "payment-id",
            Sum = 50m,
            Currency = CurrencyCode,
            PaymentStatus = PaymentStatus.New,
        };

        var order = new CustomerOrder
        {
            Id = "order-id",
            Number = "CO-0002",
            Currency = CurrencyCode,
            InPayments = [payment],
        };

        return new ProcessPaymentRequest
        {
            OrderId = order.Id,
            Order = order,
            PaymentId = payment.Id,
            Payment = payment,
            Store = new Store { Id = "store", Url = "https://shop.example", DefaultLanguage = "en-US" },
            CultureName = "en-US",
        };
    }
}
