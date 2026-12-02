using Microsoft.Extensions.Primitives;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using UnifiedContacts.Models.Dto;
using UnifiedContacts.Settings;

namespace UnifiedContacts.Engines
{
    public enum SBCLookupAuthenticationResult
    {
        Authenticated,
        Unauthorized,
        Throttled
    }

    /// <summary>
    /// Verifies the basic auth credential of the (anonymous reachable) SBC lookup endpoints.
    /// The credential is stored as a PBKDF2 hash, which is expensive by design. As the endpoints are reachable without any authentication,
    /// this class makes sure an unauthenticated caller can only cause a small, bounded amount of key derivations:
    /// - Malformed requests are rejected before any key derivation
    /// - A successful verification is cached for a short time, so legitimate traffic does not need a key derivation per request
    /// - Key derivations are limited per source address and globally per time window
    /// - Only one key derivation runs at a time
    /// Has to be registered as singleton.
    /// </summary>
    public class SBCLookupAuthenticationEngine
    {
        private const string CREDENTIAL_RECORD_VERSION = "v2";
        private const char CREDENTIAL_RECORD_SEPARATOR = '$';
        private const int PBKDF2_ITERATIONS = 600001;
        private const int HASH_LENGTH = 32;
        private const int SALT_LENGTH = 16;

        private const string BASIC_SCHEME_PREFIX = "Basic ";
        private const int MAX_SAVED_AUTHORIZATION_HEADER_LENGTH = 1024;

        private const int MAX_KEY_DERIVATIONS_PER_WINDOW_GLOBAL = 10;
        private const int MAX_KEY_DERIVATIONS_PER_WINDOW_PER_ADDRESS = 5;
        private const int MAX_TRUSTED_ADDRESSES = 64;
        private static readonly long RATE_LIMIT_WINDOW_MILLISECONDS = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        private static readonly long SUCCESS_CACHE_LIFETIME_MILLISECONDS = (long)TimeSpan.FromMinutes(15).TotalMilliseconds;

        private readonly RuntimeInfoDto _runtimeInfo;

        // Random per process - the cache only ever holds a keyed digest of the valid credential
        private readonly byte[] _cacheDigestKey = RandomNumberGenerator.GetBytes(32);
        private readonly SemaphoreSlim _keyDerivationSemaphore = new SemaphoreSlim(1, 1);
        private readonly object _stateLock = new object();

        // All fields below are guarded by _stateLock
        private byte[]? _cachedDigest;
        private string? _cachedCredentialRecord;
        private long _cachedUntil;
        private long _globalWindowStart;
        private int _globalWindowCount;
        private readonly Dictionary<string, (long WindowStart, int Count)> _addressWindows = new Dictionary<string, (long WindowStart, int Count)>();
        // Addresses that already authenticated successfully against _trustedCredentialRecord. They are exempt from the global limit (not from the per address limit),
        // so a flood of invalid requests from other addresses cannot lock out the legitimate SBC.
        private readonly HashSet<string> _trustedAddresses = new HashSet<string>();
        private string? _trustedCredentialRecord;

        /// <summary>
        /// Number of key derivations executed for request authentication since process start
        /// </summary>
        public long KeyDerivationCount => Interlocked.Read(ref _keyDerivationCount);
        private long _keyDerivationCount;

        public SBCLookupAuthenticationEngine(RuntimeInfoDto runtimeInfo)
        {
            _runtimeInfo = runtimeInfo;
        }

        /// <summary>
        /// Creates the record that is stored for a credential: PBKDF2 hash with a random salt that is stored alongside the hash
        /// </summary>
        public static string CreateCredentialRecord(byte[] credentialBytes)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(SALT_LENGTH);
            byte[] hash = Rfc2898DeriveBytes.Pbkdf2(credentialBytes, salt, PBKDF2_ITERATIONS, HashAlgorithmName.SHA256, HASH_LENGTH);
            return string.Join(CREDENTIAL_RECORD_SEPARATOR, CREDENTIAL_RECORD_VERSION, Convert.ToBase64String(salt), Convert.ToBase64String(hash));
        }

        /// <summary>
        /// Validates the basic auth credential of the request against the configured SBC lookup credential
        /// </summary>
        public SBCLookupAuthenticationResult Authenticate(HttpRequest request)
        {
            string? credentialRecord = _runtimeInfo.SBCLookup.HashedAuthenticationCredential;
            if (string.IsNullOrWhiteSpace(credentialRecord))
            {
                return SBCLookupAuthenticationResult.Unauthorized;
            }

            // Cheap validation - no key derivation for requests that can not be valid
            if (!TryGetCredentialBytes(request, out byte[] credentialBytes))
            {
                return SBCLookupAuthenticationResult.Unauthorized;
            }

            byte[] digest = HMACSHA256.HashData(_cacheDigestKey, credentialBytes);
            string addressKey = GetAddressKey(request.HttpContext.Connection.RemoteIpAddress);

            if (IsCachedSuccess(digest, credentialRecord, addressKey))
            {
                return SBCLookupAuthenticationResult.Authenticated;
            }

            // Never more than one key derivation at a time - everything else is rejected right away instead of queueing up request threads
            if (!_keyDerivationSemaphore.Wait(0))
            {
                return SBCLookupAuthenticationResult.Throttled;
            }
            try
            {
                // A concurrent request may have verified the same credential in the meantime
                if (IsCachedSuccess(digest, credentialRecord, addressKey))
                {
                    return SBCLookupAuthenticationResult.Authenticated;
                }

                if (!TryConsumeKeyDerivationBudget(addressKey, credentialRecord))
                {
                    return SBCLookupAuthenticationResult.Throttled;
                }

                if (!VerifyCredential(credentialBytes, credentialRecord))
                {
                    return SBCLookupAuthenticationResult.Unauthorized;
                }

                lock (_stateLock)
                {
                    _cachedDigest = digest;
                    _cachedCredentialRecord = credentialRecord;
                    _cachedUntil = Environment.TickCount64 + SUCCESS_CACHE_LIFETIME_MILLISECONDS;

                    if (!string.Equals(_trustedCredentialRecord, credentialRecord, StringComparison.Ordinal))
                    {
                        _trustedAddresses.Clear();
                        _trustedCredentialRecord = credentialRecord;
                    }
                    if (_trustedAddresses.Count < MAX_TRUSTED_ADDRESSES)
                    {
                        _trustedAddresses.Add(addressKey);
                    }
                }
                return SBCLookupAuthenticationResult.Authenticated;
            }
            finally
            {
                _keyDerivationSemaphore.Release();
            }
        }

        /// <summary>
        /// Extracts the credential of a 'Basic' Authorization header. Only succeeds if the credential has the shape 'username:password' the admin endpoint enforces when a credential is set
        /// </summary>
        private static bool TryGetCredentialBytes(HttpRequest request, out byte[] credentialBytes)
        {
            credentialBytes = Array.Empty<byte>();

            StringValues authorizationHeaderValues = request.Headers.Authorization;
            if (authorizationHeaderValues.Count != 1)
            {
                return false;
            }
            string? authorizationHeader = authorizationHeaderValues[0];
            if (authorizationHeader == null || !authorizationHeader.StartsWith(BASIC_SCHEME_PREFIX, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string encodedCredential = authorizationHeader.Substring(BASIC_SCHEME_PREFIX.Length).Trim();
            byte[] buffer = new byte[encodedCredential.Length];
            if (encodedCredential.Length == 0 || !Convert.TryFromBase64String(encodedCredential, buffer, out int bytesWritten))
            {
                return false;
            }

            string[] splittedCredential = Encoding.UTF8.GetString(buffer, 0, bytesWritten).Split(":");
            if (splittedCredential.Length != 2 || splittedCredential[0].Length < StaticSettings.MIN_LENGTH_SBC_LOOKUP_USERNAME || splittedCredential[1].Length < StaticSettings.MIN_LENGTH_SBC_LOOKUP_PASSWORD)
            {
                return false;
            }

            credentialBytes = buffer.AsSpan(0, bytesWritten).ToArray();
            return true;
        }

        public static bool IsCredentialWithinAuthorizationHeaderLimit(byte[] credentialBytes)
        {
            long encodedHeaderLength = BASIC_SCHEME_PREFIX.Length + ((credentialBytes.Length + 2L) / 3 * 4);
            return encodedHeaderLength <= MAX_SAVED_AUTHORIZATION_HEADER_LENGTH;
        }

        private bool IsCachedSuccess(byte[] digest, string credentialRecord, string addressKey)
        {
            lock (_stateLock)
            {
                // Bound to the stored record - changing or clearing the credential invalidates the cache
                long now = Environment.TickCount64;
                if (_cachedDigest != null
                    && now < _cachedUntil
                    && string.Equals(_cachedCredentialRecord, credentialRecord, StringComparison.Ordinal)
                    && CryptographicOperations.FixedTimeEquals(_cachedDigest, digest))
                {
                    // Sliding lifetime - an SBC that keeps sending requests never has to wait for (or be throttled on) a new key derivation
                    _cachedUntil = now + SUCCESS_CACHE_LIFETIME_MILLISECONDS;
                    if (!string.Equals(_trustedCredentialRecord, credentialRecord, StringComparison.Ordinal))
                    {
                        _trustedAddresses.Clear();
                        _trustedCredentialRecord = credentialRecord;
                    }
                    if (_trustedAddresses.Count < MAX_TRUSTED_ADDRESSES)
                    {
                        _trustedAddresses.Add(addressKey);
                    }
                    return true;
                }
                return false;
            }
        }

        private bool TryConsumeKeyDerivationBudget(string addressKey, string credentialRecord)
        {
            lock (_stateLock)
            {
                long now = Environment.TickCount64;

                if (!string.Equals(_trustedCredentialRecord, credentialRecord, StringComparison.Ordinal))
                {
                    _trustedAddresses.Clear();
                    _trustedCredentialRecord = credentialRecord;
                }

                // Entries are only added when budget is consumed, so the dictionary stays small
                foreach (string expiredAddressKey in _addressWindows.Where(entry => now - entry.Value.WindowStart >= RATE_LIMIT_WINDOW_MILLISECONDS).Select(entry => entry.Key).ToList())
                {
                    _addressWindows.Remove(expiredAddressKey);
                }
                if (now - _globalWindowStart >= RATE_LIMIT_WINDOW_MILLISECONDS)
                {
                    _globalWindowStart = now;
                    _globalWindowCount = 0;
                }

                (long WindowStart, int Count) addressWindow = _addressWindows.TryGetValue(addressKey, out (long WindowStart, int Count) existingWindow) ? existingWindow : (now, 0);
                if (addressWindow.Count >= MAX_KEY_DERIVATIONS_PER_WINDOW_PER_ADDRESS)
                {
                    return false;
                }

                if (!_trustedAddresses.Contains(addressKey))
                {
                    if (_globalWindowCount >= MAX_KEY_DERIVATIONS_PER_WINDOW_GLOBAL)
                    {
                        return false;
                    }
                    _globalWindowCount++;
                }

                _addressWindows[addressKey] = (addressWindow.WindowStart, addressWindow.Count + 1);
                return true;
            }
        }

        private bool VerifyCredential(byte[] credentialBytes, string credentialRecord)
        {
            byte[] salt;
            byte[] expectedHash;
            try
            {
                string[] splittedRecord = credentialRecord.Split(CREDENTIAL_RECORD_SEPARATOR);
                if (splittedRecord.Length == 3 && splittedRecord[0] == CREDENTIAL_RECORD_VERSION)
                {
                    salt = Convert.FromBase64String(splittedRecord[1]);
                    expectedHash = Convert.FromBase64String(splittedRecord[2]);
                }
                else
                {
                    // Legacy record (hex encoded hash, salt derived from the credential). Replaced by a salted record the next time the credential is saved in the admin page.
                    salt = credentialBytes.Reverse().ToArray();
                    expectedHash = Convert.FromHexString(credentialRecord);
                }
            }
            catch (FormatException)
            {
                return false;
            }
            if (salt.Length == 0 || expectedHash.Length != HASH_LENGTH)
            {
                return false;
            }

            Interlocked.Increment(ref _keyDerivationCount);
            byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(credentialBytes, salt, PBKDF2_ITERATIONS, HashAlgorithmName.SHA256, HASH_LENGTH);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }

        private static string GetAddressKey(IPAddress? address)
        {
            if (address == null)
            {
                return "unknown";
            }
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // A single client usually controls a whole /64
                return Convert.ToHexString(address.GetAddressBytes(), 0, 8);
            }
            return address.ToString();
        }
    }
}
