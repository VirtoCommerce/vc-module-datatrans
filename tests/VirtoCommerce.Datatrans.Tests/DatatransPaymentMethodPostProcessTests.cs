using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using VirtoCommerce.CoreModule.Core.Currency;
using VirtoCommerce.Datatrans.Core.Models.External;
using VirtoCommerce.Datatrans.Core.Services;
using VirtoCommerce.Datatrans.Data.Providers;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.PaymentModule.Core.Model;
using VirtoCommerce.PaymentModule.Model.Requests;
using Xunit;

namespace VirtoCommerce.Datatrans.Tests;

[Trait("Category", "Unit")]
public class DatatransPaymentMethodPostProcessTests
{
    private const string TransactionId = "260101120000000001";
    private const string OrderNumber = "CO-0002";
    private const string OtherOrderNumber = "CO-0001";
    private const string CurrencyCode = "CHF";
    private const decimal PaymentSum = 5000m;
    private const long PaymentSumMinor = 500000;

    private readonly Mock<IDatatransClient> _clientMock = new();
    private readonly Mock<ICurrencyService> _currencyServiceMock = new();

    public DatatransPaymentMethodPostProcessTests()
    {
        _currencyServiceMock
            .Setup(x => x.GetAllCurrenciesAsync())
            .ReturnsAsync([new Currency { Code = CurrencyCode, DecimalDigits = 2 }]);
    }

    [Theory]
    [InlineData("authorized", PaymentStatus.Authorized)]
    [InlineData("settled", PaymentStatus.Paid)]
    public async Task PostProcess_TransactionOfThePayment_ApprovesThePayment(string status, PaymentStatus expectedStatus)
    {
        // Arrange
        var request = CreateRequest();
        SetupTransaction(CreateTransaction(status));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(expectedStatus, result.NewPaymentStatus);
        Assert.Equal(expectedStatus, Payment(request).PaymentStatus);
        Assert.Equal(TransactionId, Payment(request).OuterId);
    }

    [Fact]
    public async Task PostProcess_TransactionOfAnotherOrder_IsRejected()
    {
        // Arrange
        var request = CreateRequest();
        SetupTransaction(CreateTransaction("settled", refno: OtherOrderNumber));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        AssertRejected(result, request);
    }

    [Fact]
    public async Task PostProcess_TransactionWithAnotherAmount_IsRejected()
    {
        // Arrange
        var request = CreateRequest();
        SetupTransaction(CreateTransaction("authorized", amount: 100));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        AssertRejected(result, request);
    }

    [Fact]
    public async Task PostProcess_TransactionWithoutAmount_IsRejected()
    {
        // Arrange
        var request = CreateRequest();
        var transaction = CreateTransaction("authorized");
        transaction.Detail = null;
        SetupTransaction(transaction);

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        AssertRejected(result, request);
    }

    [Fact]
    public async Task PostProcess_TransactionInAnotherCurrency_IsRejected()
    {
        // Arrange
        var request = CreateRequest();
        SetupTransaction(CreateTransaction("settled", currency: "EUR"));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        AssertRejected(result, request);
    }

    [Fact]
    public async Task PostProcess_NonPaymentTransaction_IsRejected()
    {
        // Arrange
        var request = CreateRequest();
        SetupTransaction(CreateTransaction("settled", type: "credit"));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        AssertRejected(result, request);
    }

    [Theory]
    [InlineData(PaymentStatus.Authorized)]
    [InlineData(PaymentStatus.Paid)]
    public async Task PostProcess_PaymentAlreadyApproved_IsNotProcessedAgain(PaymentStatus status)
    {
        // Arrange
        var request = CreateRequest();
        var payment = Payment(request);
        payment.PaymentStatus = status;
        payment.OuterId = "260101110000000001";
        SetupTransaction(CreateTransaction("settled"));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(status, result.NewPaymentStatus);
        Assert.Equal(status, payment.PaymentStatus);
        Assert.Equal("260101110000000001", payment.OuterId);
        Assert.Empty(payment.Captures);
        _clientMock.Verify(x => x.GetTransactionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PostProcess_AuthenticatedTransaction_IsAuthorizedForThePaymentAmountAndOrder()
    {
        // Arrange
        var request = CreateRequest();
        DatatransAuthorizeAuthenticatedRequest authorizeRequest = null;

        _clientMock
            .SetupSequence(x => x.GetTransactionAsync(TransactionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTransaction("authenticated", refno: null))
            .ReturnsAsync(CreateTransaction("authorized"));
        _clientMock
            .Setup(x => x.AuthorizeAuthenticatedAsync(TransactionId, It.IsAny<DatatransAuthorizeAuthenticatedRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, DatatransAuthorizeAuthenticatedRequest, CancellationToken>((_, x, _) => authorizeRequest = x)
            .ReturnsAsync(new DatatransAuthorizeResponse());

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(PaymentStatus.Authorized, Payment(request).PaymentStatus);
        Assert.NotNull(authorizeRequest);
        Assert.Equal(PaymentSumMinor, authorizeRequest.Amount);
        Assert.Equal(OrderNumber, authorizeRequest.Refno);
    }

    [Theory]
    [InlineData(100, null)]
    [InlineData(PaymentSumMinor, OtherOrderNumber)]
    public async Task PostProcess_AuthenticatedTransactionOfAnotherPayment_IsNotAuthorized(long amount, string refno)
    {
        // Arrange
        var request = CreateRequest();
        SetupTransaction(CreateTransaction("authenticated", amount: amount, refno: refno));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        AssertRejected(result, request);
        _clientMock.Verify(x => x.AuthorizeAuthenticatedAsync(It.IsAny<string>(), It.IsAny<DatatransAuthorizeAuthenticatedRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(0L, CurrencyCode, "payment", null)]
    [InlineData(0L, null, null, null)]
    [InlineData(PaymentSumMinor, CurrencyCode, "payment", "261215161020843348")]
    public async Task PostProcess_SecureFieldsTransactionOfThePayment_IsAuthorized(long amount, string currency, string type, string refno)
    {
        // Arrange: Secure Fields initializes the transaction without a reference; before authorization Datatrans
        // may return no authorized amount (0 in the model), currency, type or reference
        var request = CreateRequest();
        Payment(request).OuterId = TransactionId;
        DatatransAuthorizeAuthenticatedRequest authorizeRequest = null;

        _clientMock
            .SetupSequence(x => x.GetTransactionAsync(TransactionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTransaction("authenticated", amount: amount, currency: currency, refno: refno, type: type))
            .ReturnsAsync(CreateTransaction("authorized"));
        _clientMock
            .Setup(x => x.AuthorizeAuthenticatedAsync(TransactionId, It.IsAny<DatatransAuthorizeAuthenticatedRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, DatatransAuthorizeAuthenticatedRequest, CancellationToken>((_, x, _) => authorizeRequest = x)
            .ReturnsAsync(new DatatransAuthorizeResponse());

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal(PaymentStatus.Authorized, Payment(request).PaymentStatus);
        Assert.Equal(PaymentSumMinor, authorizeRequest.Amount);
        Assert.Equal(OrderNumber, authorizeRequest.Refno);
    }

    [Theory]
    [InlineData("MDm6zHBNh")]
    [InlineData(null)]
    public async Task PostProcess_SecureFieldsTransactionOfThePayment_WithItsOwnReference_IsAuthorized(string datatransRefno)
    {
        // Arrange: Secure Fields initializes the transaction without a reference, so Datatrans may assign its own one
        // and keep it after authorization; the transaction the payment initialized is bound by its id
        var request = CreateRequest();
        Payment(request).OuterId = TransactionId;

        _clientMock
            .SetupSequence(x => x.GetTransactionAsync(TransactionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTransaction("authenticated", amount: 0, refno: datatransRefno))
            .ReturnsAsync(CreateTransaction("authorized", refno: datatransRefno));
        _clientMock
            .Setup(x => x.AuthorizeAuthenticatedAsync(TransactionId, It.IsAny<DatatransAuthorizeAuthenticatedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatatransAuthorizeResponse());

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal(PaymentStatus.Authorized, Payment(request).PaymentStatus);
    }

    [Fact]
    public async Task PostProcess_AuthenticatedTransactionWithAnotherReference_WithoutStoredTransaction_IsRejected()
    {
        // Arrange: a payment that holds no transaction is bound by the order's reference only
        var request = CreateRequest();
        SetupTransaction(CreateTransaction("authenticated", amount: 0, refno: "MDm6zHBNh"));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Contains("(refno)", result.ErrorMessage);
        _clientMock.Verify(x => x.AuthorizeAuthenticatedAsync(It.IsAny<string>(), It.IsAny<DatatransAuthorizeAuthenticatedRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PostProcess_TransactionOtherThanTheInitializedOne_IsRejected()
    {
        // Arrange: the payment holds the transaction its initialization created; the callback names another one
        var request = CreateRequest();
        Payment(request).OuterId = "260101110000000009";
        SetupTransaction(CreateTransaction("settled"));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Contains("(transaction)", result.ErrorMessage);
        Assert.Equal(PaymentStatus.Pending, Payment(request).PaymentStatus);
        Assert.Equal("260101110000000009", Payment(request).OuterId);
        _clientMock.Verify(x => x.GetTransactionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PostProcess_SecureFieldsTransactionWithAnotherAmount_IsNotAuthorized()
    {
        // Arrange
        var request = CreateRequest();
        Payment(request).OuterId = TransactionId;
        SetupTransaction(CreateTransaction("authenticated", amount: 100, refno: null));

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Contains("(amount)", result.ErrorMessage);
        _clientMock.Verify(x => x.AuthorizeAuthenticatedAsync(It.IsAny<string>(), It.IsAny<DatatransAuthorizeAuthenticatedRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PostProcess_SecureFieldsTransactionAuthorizedForAnotherAmount_IsRejected()
    {
        // Arrange: after authorization every value is checked again
        var request = CreateRequest();
        Payment(request).OuterId = TransactionId;

        _clientMock
            .SetupSequence(x => x.GetTransactionAsync(TransactionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTransaction("authenticated", amount: 0, refno: null))
            .ReturnsAsync(CreateTransaction("authorized", amount: 100));
        _clientMock
            .Setup(x => x.AuthorizeAuthenticatedAsync(TransactionId, It.IsAny<DatatransAuthorizeAuthenticatedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatatransAuthorizeResponse());

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Contains("(amount)", result.ErrorMessage);
        Assert.False(Payment(request).IsApproved);
    }

    [Fact]
    public async Task PostProcess_FailedTransaction_DeclinesThePayment()
    {
        // Arrange
        var request = CreateRequest();
        var transaction = CreateTransaction("failed", refno: null);
        transaction.Detail = null;
        SetupTransaction(transaction);

        // Act
        var result = await CreateMethod().PostProcessPaymentAsync(request, TestContext.Current.CancellationToken);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(PaymentStatus.Declined, result.NewPaymentStatus);
    }

    private DatatransPaymentMethod CreateMethod()
    {
        return new DatatransPaymentMethod(_clientMock.Object, _currencyServiceMock.Object);
    }

    private void SetupTransaction(DatatransTransaction transaction)
    {
        _clientMock
            .Setup(x => x.GetTransactionAsync(TransactionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(transaction);
    }

    private static void AssertRejected(PostProcessPaymentRequestResult result, PostProcessPaymentRequest request)
    {
        var payment = Payment(request);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrEmpty(result.ErrorMessage));
        Assert.Equal(PaymentStatus.Pending, payment.PaymentStatus);
        Assert.False(payment.IsApproved);
        Assert.Null(payment.OuterId);
        Assert.Empty(payment.Captures);
        Assert.Equal("New", ((CustomerOrder)request.Order).Status);
    }

    private static PaymentIn Payment(PostProcessPaymentRequest request)
    {
        return (PaymentIn)request.Payment;
    }

    private static PostProcessPaymentRequest CreateRequest()
    {
        var payment = new PaymentIn
        {
            Id = "payment-id",
            Sum = PaymentSum,
            Currency = CurrencyCode,
            PaymentStatus = PaymentStatus.Pending,
            Captures = new List<OrdersModule.Core.Model.Capture>(),
        };

        var order = new CustomerOrder
        {
            Id = "order-id",
            Number = OrderNumber,
            Currency = CurrencyCode,
            Status = "New",
            InPayments = [payment],
        };

        return new PostProcessPaymentRequest
        {
            OrderId = order.Id,
            Order = order,
            PaymentId = payment.Id,
            Payment = payment,
            Parameters = new NameValueCollection { ["datatransTrxId"] = TransactionId },
        };
    }

    private static DatatransTransaction CreateTransaction(
        string status,
        long amount = PaymentSumMinor,
        string currency = CurrencyCode,
        string refno = OrderNumber,
        string type = "payment")
    {
        return new DatatransTransaction
        {
            TransactionId = TransactionId,
            Type = type,
            Status = status,
            Currency = currency,
            Refno = refno,
            Detail = new DatatransTransactionDetail
            {
                Authorize = new DatatransTransactionAmount { Amount = amount },
            },
        };
    }
}
