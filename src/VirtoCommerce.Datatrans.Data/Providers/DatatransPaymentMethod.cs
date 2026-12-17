using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VirtoCommerce.CoreModule.Core.Currency;
using VirtoCommerce.Datatrans.Core;
using VirtoCommerce.Datatrans.Core.Models.External;
using VirtoCommerce.Datatrans.Core.Services;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.PaymentModule.Core.Model;
using VirtoCommerce.PaymentModule.Model.Requests;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.StoreModule.Core.Model;

namespace VirtoCommerce.Datatrans.Data.Providers;

public class DatatransPaymentMethod(IDatatransClient datatransClient, ICurrencyService currencyService) : PaymentMethod(nameof(DatatransPaymentMethod)), ISupportCaptureFlow, ISupportRefundFlow
{
    public override PaymentMethodType PaymentMethodType => PaymentMethodType.Standard;
    public override PaymentMethodGroupType PaymentMethodGroupType => PaymentMethodGroupType.BankCard;

    private const string AuthenticatedStatus = "authenticated";
    private const string PaymentTransactionType = "payment";

    #region Overrides

    public override Task<ValidatePostProcessRequestResult> ValidatePostProcessRequestAsync(NameValueCollection queryString, CancellationToken cancellationToken = default)
    {
        var transactionId = queryString["transactionId"] ?? queryString["datatransTrxId"];

        var result = new ValidatePostProcessRequestResult
        {
            IsSuccess = !transactionId.IsNullOrEmpty(),
            OuterId = transactionId,
        };

        return Task.FromResult(result);
    }

    #endregion

    #region Protected async methods

    public override async Task<ProcessPaymentRequestResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default)
    {
        var payment = (PaymentIn)request.Payment;

        var initRequest = await CreateInitRequest(request);
        var isLightbox = IsLightboxMode();

        var initResponse = isLightbox
            ? await datatransClient.InitLightboxTransactionAsync(initRequest, cancellationToken)
            : await datatransClient.InitTransactionAsync(initRequest, cancellationToken);

        var success = initResponse.Error is null && !initResponse.TransactionId.IsNullOrEmpty();

        payment.OuterId = initResponse.TransactionId;
        payment.PaymentStatus = success ? PaymentStatus.Pending : PaymentStatus.Voided;
        payment.Status = payment.PaymentStatus.ToString();

        return await CreateInitRequestResult(initResponse, request);
    }

    public override async Task<PostProcessPaymentRequestResult> PostProcessPaymentAsync(PostProcessPaymentRequest request, CancellationToken cancellationToken = default)
    {
        var order = (CustomerOrder)request.Order;
        var payment = (PaymentIn)request.Payment;

        if (IsApproved(payment.PaymentStatus))
        {
            return PaymentAlreadyApproved(order, payment);
        }

        var transactionId = GetCallbackTransactionId(request);

        if (transactionId.IsNullOrEmpty())
        {
            return new PostProcessPaymentRequestResult
            {
                IsSuccess = false,
                ErrorMessage = "transactionId not found",
            };
        }

        var mismatch = GetTransactionMismatch(transactionId, payment);
        if (mismatch != null)
        {
            return PaymentTransactionMismatch(mismatch);
        }

        var transaction = await datatransClient.GetTransactionAsync(transactionId, cancellationToken);

        if (transaction.Status is AuthenticatedStatus)
        {
            mismatch = await CheckPaymentTransactionAsync(transaction, request);
            if (mismatch != null)
            {
                return PaymentTransactionMismatch(mismatch);
            }

            transaction = await AuthorizeAuthenticatedAsync(transactionId, transaction, request, cancellationToken);
        }

        mismatch = IsApproved(ConvertStatus(transaction.Status)) ? await CheckPaymentTransactionAsync(transaction, request) : null;
        if (mismatch != null)
        {
            return PaymentTransactionMismatch(mismatch);
        }

        var result = GetDatatransPostResult(transaction, order, payment);

        return result;
    }

    public override async Task<VoidPaymentRequestResult> VoidProcessPaymentAsync(VoidPaymentRequest request, CancellationToken cancellationToken = default)
    {
        var payment = (PaymentIn)request.Payment;

        if (payment.PaymentStatus == PaymentStatus.Voided)
        {
            return new VoidPaymentRequestResult
            {
                IsSuccess = true,
                NewPaymentStatus = PaymentStatus.Voided,
            };
        }

        if (payment.PaymentStatus == PaymentStatus.Paid || payment.CapturedDate.HasValue)
        {
            return new VoidPaymentRequestResult
            {
                IsSuccess = false,
                ErrorMessage = "Cannot void a captured payment. Use refund instead.",
            };
        }

        var transactionId = GetTransactionId(request);
        var response = await datatransClient.VoidAsync(transactionId, cancellationToken);

        if (response.Error != null)
        {
            var transaction = await datatransClient.GetTransactionAsync(transactionId, cancellationToken);
            payment.OuterId = transactionId;
            payment.PaymentStatus = ConvertStatus(transaction.Status);
        }

        payment.Status = payment.PaymentStatus.ToString();

        return new VoidPaymentRequestResult
        {
            IsSuccess = response.Error == null,
            NewPaymentStatus = payment.PaymentStatus,
            ErrorMessage = response.Error?.Message,
        };
    }

    public override async Task<CapturePaymentRequestResult> CaptureProcessPaymentAsync(CapturePaymentRequest request, CancellationToken cancellationToken = default)
    {
        var payment = (PaymentIn)request.Payment;
        var transactionId = GetTransactionId(request);

        var airlineData = request.Parameters?.Get("airlineData");

        var alreadyCaptured = payment.Captures.Sum(x => x.Amount);
        var total = payment.Sum;

        var amountToCapture = request.CaptureAmount ?? total - alreadyCaptured;

        if (amountToCapture <= 0m)
        {
            return new CapturePaymentRequestResult
            {
                IsSuccess = true,
                NewPaymentStatus = payment.PaymentStatus,
                ErrorMessage = null,
            };
        }

        var transaction = await datatransClient.GetTransactionAsync(transactionId, cancellationToken);
        var amountMinor = await ToMinorUnits(payment.Currency, amountToCapture);

        var captureRequest = new DatatransCaptureRequest
        {
            Amount = amountMinor,
            Currency = payment.Currency,
            Refno = transaction.Refno,
            AirlineData = airlineData
        };

        var response = await datatransClient.CaptureAsync(transactionId, captureRequest, cancellationToken);

        payment.OuterId = transactionId;

        if (response.Error == null)
        {
            transaction = await datatransClient.GetTransactionAsync(transactionId, cancellationToken);
            payment.PaymentStatus = ConvertStatus(transaction.Status);
            payment.CapturedDate ??= DateTime.UtcNow;

            payment.Captures ??= new List<Capture>();
            payment.Captures.Add(new Capture
            {
                TransactionId = transaction.TransactionId,
                Amount = amountToCapture,
                Currency = payment.Currency,
                CreatedDate = DateTime.UtcNow,
                OuterId = transaction.TransactionId,
            });
        }
        else
        {
            payment.PaymentStatus = PaymentStatus.Error;
        }

        payment.Status = payment.PaymentStatus.ToString();

        return new CapturePaymentRequestResult
        {
            IsSuccess = response.Error == null,
            NewPaymentStatus = payment.PaymentStatus,
            ErrorMessage = response.Error?.Message,
        };
    }

    public override async Task<RefundPaymentRequestResult> RefundProcessPaymentAsync(RefundPaymentRequest request, CancellationToken cancellationToken = default)
    {
        var payment = (PaymentIn)request.Payment;
        var transactionId = GetTransactionId(request);

        if (!payment.CapturedDate.HasValue)
        {
            return new RefundPaymentRequestResult
            {
                IsSuccess = false,
                ErrorMessage = "No captured amount to refund.",
            };
        }

        if (payment.PaymentStatus == PaymentStatus.Refunded)
        {
            return new RefundPaymentRequestResult
            {
                IsSuccess = false,
                ErrorMessage = "Refund amount exceeds captured amount.",
            };
        }

        var amountToRefund = request.AmountToRefund;

        if (amountToRefund <= 0m)
        {
            return new RefundPaymentRequestResult
            {
                IsSuccess = false,
                ErrorMessage = "Refund amount must be greater than zero.",
            };
        }

        var transaction = await datatransClient.GetTransactionAsync(transactionId, cancellationToken);
        var amountMinor = await ToMinorUnits(payment.Currency, amountToRefund);

        var refundRequest = new DatatransRefundRequest
        {
            Amount = amountMinor,
            Currency = payment.Currency,
            Refno = transaction.Refno,
        };

        var response = await datatransClient.RefundAsync(transactionId, refundRequest, cancellationToken);

        if (response.Error == null)
        {
            transaction = await datatransClient.GetTransactionAsync(transactionId, cancellationToken);
            payment.PaymentStatus = ConvertStatus(transaction.Status);
        }

        payment.Status = payment.PaymentStatus.ToString();

        return new RefundPaymentRequestResult
        {
            IsSuccess = response.Error == null,
            NewPaymentStatus = payment.PaymentStatus,
            ErrorMessage = response.Error?.Message,
        };
    }

    #endregion

    #region Extension points

    protected virtual async Task<DatatransInitRequest> CreateInitRequest(ProcessPaymentRequest request)
    {
        var store = (Store)request.Store;
        var order = (CustomerOrder)request.Order;
        var payment = (PaymentIn)request.Payment;

        var url = (store.SecureUrl.IsNullOrEmpty() ? store.Url : store.SecureUrl)?.TrimEnd('/');

        var result = AbstractTypeFactory<DatatransInitRequest>.TryCreateInstance();

        var currency = GetCurrency(order, payment);

        result.Amount = await ToMinorUnits(currency, payment.Sum);
        result.Currency = currency;

        var returnUrl = Settings.GetValue<string>(ModuleConstants.Settings.General.ReturnUrl)
            .Replace("{orderId}", order.Id)
            .TrimStart('/');

        var fullReturnUrl = $"{url}/{returnUrl}";

        if (IsLightboxMode())
        {
            // Lightbox accepts a `language` parameter; Secure Fields does not and returns
            // "Unrecognized property: language" when present.
            // Use EmptyToNull() so an empty CultureName falls back to the store default
            // (matches the pattern used for Currency above).
            result.Language = MapToDatatransLanguage(request.CultureName.EmptyToNull() ?? store.DefaultLanguage);

            // Lightbox uses redirect object instead of returnUrl/returnMethod
            result.Refno = GetRefno(order);

            var paymentMethodsSetting = Settings.GetValue<string>(ModuleConstants.Settings.General.LightboxPaymentMethods);
            if (!paymentMethodsSetting.IsNullOrEmpty())
            {
                result.PaymentMethods = paymentMethodsSetting
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }

            var autoSettle = Settings.GetValue<bool>(ModuleConstants.Settings.General.LightboxAutoSettle);
            if (autoSettle)
            {
                result.AutoSettle = true;
            }

            result.Redirect = new DatatransRedirect
            {
                SuccessUrl = fullReturnUrl,
                CancelUrl = fullReturnUrl,
                ErrorUrl = fullReturnUrl,
            };
        }
        else
        {
            // Secure Fields uses returnUrl/returnMethod
            result.ReturnUrl = fullReturnUrl;
            result.ReturnMethod = "GET";
        }

        return result;
    }

    protected virtual Task<ProcessPaymentRequestResult> CreateInitRequestResult(DatatransInitResponse initResponse, ProcessPaymentRequest request)
    {
        var payment = (PaymentIn)request.Payment;

        var result = new ProcessPaymentRequestResult
        {
            IsSuccess = initResponse.Error == null,
            NewPaymentStatus = payment.PaymentStatus,
            ErrorMessage = initResponse.Error?.Message,
        };

        if (result.IsSuccess)
        {
            // the caller stores the OuterId with the payment: the callback must name this transaction
            result.OuterId = initResponse.TransactionId;

            var isLightbox = IsLightboxMode();

            result.PublicParameters = new()
            {
                ["transactionId"] = initResponse.TransactionId,
                ["clientScript"] = isLightbox
                    ? datatransClient.GetLightboxScriptUrl()
                    : datatransClient.GetSecureFieldsScriptUrl(),
                ["startUrl"] = datatransClient.BuildStartPaymentUri(initResponse.TransactionId).ToString(),
                ["paymentMode"] = isLightbox ? "Lightbox" : "SecureFields",
            };
        }

        return Task.FromResult(result);
    }

    private static string GetCallbackTransactionId(PostProcessPaymentRequest request)
    {
        return request.Parameters?.Get("transactionId") ?? request.Parameters?.Get("datatransTrxId");
    }

    // null when the transaction matches the payment, else the name of the differing value
    private async Task<string> CheckPaymentTransactionAsync(DatatransTransaction transaction, PostProcessPaymentRequest request)
    {
        if (await IsPaymentTransaction(transaction, request))
        {
            return null;
        }

        return await GetPaymentTransactionMismatch(transaction, request) ?? "transaction";
    }

    private async Task<DatatransTransaction> AuthorizeAuthenticatedAsync(string transactionId, DatatransTransaction transaction, PostProcessPaymentRequest request, CancellationToken cancellationToken)
    {
        var authorizeRequest = await CreateAuthorizeRequest(transaction, request);
        await datatransClient.AuthorizeAuthenticatedAsync(transactionId, authorizeRequest, cancellationToken);

        return await datatransClient.GetTransactionAsync(transactionId, cancellationToken);
    }

    protected virtual async Task<DatatransAuthorizeAuthenticatedRequest> CreateAuthorizeRequest(DatatransTransaction transaction, PostProcessPaymentRequest request)
    {
        var order = (CustomerOrder)request.Order;
        var payment = (PaymentIn)request.Payment;

        var result = AbstractTypeFactory<DatatransAuthorizeAuthenticatedRequest>.TryCreateInstance();

        result.Amount = await ToMinorUnits(GetCurrency(order, payment), payment.Sum);
        result.Refno = GetRefno(order);

        return result;
    }

    /// <summary>
    /// The merchant reference (refno) that binds a Datatrans transaction to the order.
    /// It is sent when the transaction is initialized (Lightbox) or authorized (Secure Fields)
    /// and must match before a transaction other than the one the payment initialized approves the payment.
    /// </summary>
    protected virtual string GetRefno(CustomerOrder order)
    {
        return order.Number ?? order.Id;
    }

    /// <summary>
    /// Checks that the Datatrans transaction was made for this payment: a payment transaction
    /// with the order's reference and exactly the payment's amount and currency.
    /// An authenticated transaction is not authorized yet, so it may have no reference or amount.
    /// </summary>
    protected virtual async Task<bool> IsPaymentTransaction(DatatransTransaction transaction, PostProcessPaymentRequest request)
    {
        return await GetPaymentTransactionMismatch(transaction, request) == null;
    }

    /// <summary>
    /// The name of the first transaction value that does not match the payment, or null when it matches.
    /// An authorized or settled transaction must carry the payment type and the payment's amount and currency.
    /// The transaction the payment initialized (payment.OuterId) is bound to the payment by its id; any other one
    /// must carry the order's reference. Secure Fields initializes a transaction without a reference, so Datatrans
    /// may report a reference of its own for it. An authenticated (Secure Fields, 3-D Secure) transaction is not
    /// authorized yet: when the payment initialized it, values Datatrans does not return yet are not compared.
    /// </summary>
    protected virtual async Task<string> GetPaymentTransactionMismatch(DatatransTransaction transaction, PostProcessPaymentRequest request)
    {
        var order = (CustomerOrder)request.Order;
        var payment = (PaymentIn)request.Payment;

        var currency = GetCurrency(order, payment);
        var expectedAmount = await ToMinorUnits(currency, payment.Sum);

        var isInitializedByPayment = IsInitializedByPayment(transaction, payment);

        // an authenticated transaction is not authorized yet; the one the payment initialized may still lack values
        var isPending = transaction.Status is AuthenticatedStatus;
        var mayLackValues = isPending && isInitializedByPayment;

        if (!MatchesOrMissing(transaction.Type, PaymentTransactionType, mayLackValues))
        {
            return "type";
        }

        if (!MatchesOrMissing(transaction.Currency, currency, mayLackValues))
        {
            return "currency";
        }

        if (!isInitializedByPayment && !MatchesOrMissing(transaction.Refno, GetRefno(order), isPending, StringComparison.Ordinal))
        {
            return "refno";
        }

        return IsExpectedAmount(transaction.Detail?.Authorize?.Amount, expectedAmount, isPending, mayLackValues) ? null : "amount";
    }

    private static bool IsInitializedByPayment(DatatransTransaction transaction, PaymentIn payment)
    {
        return !payment.OuterId.IsNullOrEmpty() && payment.OuterId == transaction.TransactionId;
    }

    private static bool MatchesOrMissing(string value, string expected, bool mayBeMissing, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        return string.Equals(value, expected, comparison) || (mayBeMissing && value.IsNullOrEmpty());
    }

    // the amount has no null value in the model: 0 means Datatrans returned no authorized amount
    private static bool IsExpectedAmount(long? authorizedAmount, long expectedAmount, bool isPending, bool isInitializedByPayment)
    {
        if (authorizedAmount == expectedAmount)
        {
            return true;
        }

        var isMissing = authorizedAmount is null || (isInitializedByPayment && authorizedAmount == 0);

        return isPending && isMissing;
    }

    /// <summary>
    /// A payment holds the transaction its initialization created (payment.OuterId); a callback that names another
    /// transaction is refused. Payments created before the transaction was stored are checked by the transaction values only.
    /// </summary>
    protected virtual string GetTransactionMismatch(string transactionId, PaymentIn payment)
    {
        return payment.OuterId.IsNullOrEmpty() || payment.OuterId == transactionId ? null : "transaction";
    }

    #endregion

    #region Helpers

    private bool IsLightboxMode()
    {
        var mode = Settings.GetValue<string>(ModuleConstants.Settings.General.PaymentMode);
        return mode.EqualsIgnoreCase("Lightbox");
    }

    // Datatrans-supported UI languages for Redirect and Lightbox; any other value causes the
    // API to return HTTP 400. See https://docs.datatrans.ch/docs/redirect-lightbox#language-support
    // Supported: English, German, French, Italian, Spanish, Greek, Norwegian, Danish,
    //            Polish, Portuguese, Russian, Japanese.
    private static readonly HashSet<string> _datatransLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "en", "de", "fr", "it", "es", "el", "no", "da", "pl", "pt", "ru", "ja",
    };

    // .NET culture subtags that map to a different Datatrans language code.
    // Norwegian: .NET uses "nb" (Bokmål) and "nn" (Nynorsk); Datatrans expects "no".
    private static readonly Dictionary<string, string> _languageAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nb"] = "no",
        ["nn"] = "no",
    };

    private static string MapToDatatransLanguage(string cultureName)
    {
        if (string.IsNullOrEmpty(cultureName))
        {
            return null;
        }

        var code = cultureName.Split('-')[0].ToLowerInvariant();

        if (_languageAliases.TryGetValue(code, out var alias))
        {
            code = alias;
        }

        return _datatransLanguages.Contains(code) ? code : null;
    }

    private static string GetCurrency(CustomerOrder order, PaymentIn payment)
    {
        return payment.Currency.EmptyToNull() ?? order.Currency;
    }

    private static bool IsApproved(PaymentStatus status)
    {
        return status is PaymentStatus.Authorized or PaymentStatus.Paid;
    }

    private static string GetTransactionId(PaymentRequestBase context)
    {
        var payment = (PaymentIn)context.Payment;

        var transactionId =
            payment?.OuterId
            ?? context.Parameters?.Get("transactionId")
            ?? context.OuterId;

        return transactionId;
    }

    private async Task<long> ToMinorUnits(string currencyCode, decimal amount)
    {
        const int @base = 10;
        var currency = (await currencyService.GetAllCurrenciesAsync()).FirstOrDefault(x => x.Code.EqualsIgnoreCase(currencyCode));
        var multiplier = currency != null
            ? (decimal)Math.Pow(@base, currency.DecimalDigits) // 1, 100, or 1000
            : 100m;

        return (long)Math.Round(amount * multiplier, MidpointRounding.AwayFromZero);
    }

    #endregion

    #region Post process status mappers

    private static PostProcessPaymentRequestResult GetDatatransPostResult(DatatransTransaction transaction, CustomerOrder order, PaymentIn payment)
    {
        var newStatus = ConvertStatus(transaction.Status);

        return newStatus switch
        {
            PaymentStatus.Authorized or PaymentStatus.Paid => PaymentApproved(transaction, order, payment, newStatus),
            PaymentStatus.Declined => PaymentDeclined(transaction, payment),
            PaymentStatus.Pending => PaymentPending(transaction, payment),
            _ => PaymentInvalid(transaction, payment),
        };
    }

    private static PostProcessPaymentRequestResult PaymentApproved(DatatransTransaction transaction, CustomerOrder order, PaymentIn payment, PaymentStatus newStatus)
    {
        var result = new PostProcessPaymentRequestResult
        {
            NewPaymentStatus = newStatus,
            OrderId = order.Id,
            OuterId = transaction.TransactionId,
            IsSuccess = true,
        };

        payment.PaymentStatus = newStatus;
        payment.Status = newStatus.ToString();
        payment.IsApproved = true;
        payment.OuterId = transaction.TransactionId;
        payment.AuthorizedDate ??= DateTime.UtcNow;

        payment.CapturedDate ??= DateTime.UtcNow;
        payment.Captures ??= new List<Capture>();
        if (newStatus != PaymentStatus.Authorized)
        {
            payment.Captures.Add(new Capture
            {
                TransactionId = transaction.TransactionId,
                Amount = payment.Sum,
                Currency = payment.Currency,
                CreatedDate = DateTime.UtcNow,
                OuterId = transaction.TransactionId,
            });
        }

        var note = $"Transaction ID: {transaction.TransactionId}";
        if (!string.IsNullOrEmpty(transaction.MerchantId))
        {
            note += $", Merchant ID: {transaction.MerchantId}";
        }

        payment.Comment = $"Paid successfully via Datatrans. {note}{Environment.NewLine}";
        order.Status = "Processing";

        var paymentGatewayTransaction = new PaymentGatewayTransaction
        {
            IsProcessed = true,
            ProcessedDate = DateTime.UtcNow,
            CurrencyCode = payment.Currency,
            Amount = payment.Sum,
            Note = note,
            ResponseData = JsonConvert.SerializeObject(transaction),
        };

        payment.Transactions ??= new List<PaymentGatewayTransaction>();
        payment.Transactions.Add(paymentGatewayTransaction);

        return result;
    }

    private static PostProcessPaymentRequestResult PaymentAlreadyApproved(CustomerOrder order, PaymentIn payment)
    {
        return new PostProcessPaymentRequestResult
        {
            NewPaymentStatus = payment.PaymentStatus,
            OrderId = order.Id,
            OuterId = payment.OuterId,
            IsSuccess = true,
        };
    }

    private static PostProcessPaymentRequestResult PaymentTransactionMismatch(string mismatch)
    {
        return new PostProcessPaymentRequestResult
        {
            IsSuccess = false,
            ErrorMessage = $"The Datatrans transaction does not match the payment ({mismatch})",
        };
    }

    private static PostProcessPaymentRequestResult PaymentDeclined(DatatransTransaction transaction, PaymentIn payment)
    {
        var error = transaction.Error != null ? JsonConvert.SerializeObject(transaction.Error) : "Invalid Datatrans response";
        var errorMessage = $"Your transaction was declined: {error}";

        payment.Status = nameof(PaymentStatus.Declined);
        payment.ProcessPaymentResult = new ProcessPaymentRequestResult { ErrorMessage = errorMessage };
        payment.Comment = $"{errorMessage}{Environment.NewLine}";

        return new PostProcessPaymentRequestResult
        {
            NewPaymentStatus = PaymentStatus.Declined,
            ErrorMessage = errorMessage,
        };
    }

    private static PostProcessPaymentRequestResult PaymentPending(DatatransTransaction transaction, PaymentIn payment)
    {
        var error = transaction.Error != null ? JsonConvert.SerializeObject(transaction.Error) : "Invalid Datatrans response";
        var errorMessage = $"Your transaction is pending: {error}";

        payment.ProcessPaymentResult = new ProcessPaymentRequestResult { ErrorMessage = errorMessage };
        payment.Comment = $"{errorMessage}{Environment.NewLine}";
        payment.OuterId ??= transaction.TransactionId;

        return new PostProcessPaymentRequestResult
        {
            ErrorMessage = errorMessage,
            IsSuccess = true,
            OuterId = transaction.TransactionId,
        };
    }

    private static PostProcessPaymentRequestResult PaymentInvalid(DatatransTransaction transaction, PaymentIn payment)
    {
        var error = transaction.Error != null ? JsonConvert.SerializeObject(transaction.Error) : "Invalid Datatrans response";
        var errorMessage = $"There was an error processing your transaction: {error}";

        payment.Status = nameof(PaymentStatus.Error);
        payment.ProcessPaymentResult = new ProcessPaymentRequestResult { ErrorMessage = errorMessage };
        payment.Comment = $"{errorMessage}{Environment.NewLine}";

        return new PostProcessPaymentRequestResult { ErrorMessage = errorMessage };
    }

    private static PaymentStatus ConvertStatus(string status)
    {
        return status switch
        {
            "initialized" => PaymentStatus.Pending,
            AuthenticatedStatus => PaymentStatus.Pending,
            "authorized" => PaymentStatus.Authorized,
            "settled" => PaymentStatus.Paid,
            "canceled" => PaymentStatus.Voided,
            "transmitted" => PaymentStatus.Pending,
            "failed" => PaymentStatus.Declined,
            _ => PaymentStatus.Error,
        };
    }

    #endregion
}
