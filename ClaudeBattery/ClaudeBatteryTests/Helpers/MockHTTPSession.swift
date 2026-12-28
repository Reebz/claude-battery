import Foundation
@testable import ClaudeBattery

/// A test double for URLSession that returns preconfigured responses.
/// Thread-safe via actor-isolated request history.
final class MockHTTPSession: HTTPDataFetching, @unchecked Sendable {

    // MARK: - Stubbing

    var responseData: Data = Data()
    var responseStatusCode: Int = 200
    var responseError: Error?
    /// Response headers for the default (non-override) answer, e.g. Cloudflare's `cf-mitigated`.
    var responseHeaders: [String: String]?

    /// URL-based response overrides. When a request URL contains a matching key,
    /// the corresponding (data, statusCode) is returned instead of the default.
    var urlOverrides: [String: (data: Data, statusCode: Int)] = [:]

    /// Answers for one session: session key, then path. Only a request that carries its own `Cookie`
    /// header has a session of its own to look up, so the sign-in's organizations request, which
    /// goes out with the shared jar, never matches.
    var sessionAnswers: [String: [String: Answer]] = [:]

    enum Answer {
        case http(Int, body: String = "{}", headers: [String: String]? = nil)
        case failure(URLError.Code)

        static func email(_ address: String) -> Answer { .http(200, body: #"{"email_address":"\#(address)"}"#) }
    }

    /// Runs before each answer, to change something while a request is out.
    var beforeAnswer: (@MainActor (URLRequest) async -> Void)?

    // MARK: - Request capture (actor-isolated for async safety)

    private let _storage = RequestStorage()

    var capturedRequests: [URLRequest] { _storage.requests }
    var lastRequest: URLRequest? { _storage.requests.last }

    // MARK: - HTTPDataFetching

    func data(for request: URLRequest) async throws -> (Data, URLResponse) {
        _storage.append(request)
        await beforeAnswer?(request)

        if let error = responseError {
            throw error
        }

        let url = request.url ?? URL(string: "https://claude.ai")!

        let ownSession = request.value(forHTTPHeaderField: "Cookie")?
            .components(separatedBy: ";").map { $0.trimmingCharacters(in: .whitespaces) }
            .first { $0.hasPrefix("sessionKey=") }.map { String($0.dropFirst("sessionKey=".count)) }
        switch ownSession.flatMap({ sessionAnswers[$0]?[url.path] }) {
        case .http(let status, let body, let headers):
            return (Data(body.utf8), HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/1.1", headerFields: headers)!)
        case .failure(let code):
            throw URLError(code)
        case nil:
            break
        }

        // Check URL-based overrides first
        let urlString = url.absoluteString
        for (key, override) in urlOverrides {
            if urlString.contains(key) {
                let response = HTTPURLResponse(
                    url: url,
                    statusCode: override.statusCode,
                    httpVersion: "HTTP/1.1",
                    headerFields: nil
                )!
                return (override.data, response)
            }
        }

        // Unless a test says otherwise, `/api/account` names nobody and a stored session is dead.
        let refusal = url.path == "/api/account" ? 403
            : url.path == "/api/organizations" && ownSession != nil ? 401 : nil
        if let refusal {
            return (Data(), HTTPURLResponse(url: url, statusCode: refusal, httpVersion: "HTTP/1.1", headerFields: nil)!)
        }

        let response = HTTPURLResponse(
            url: url,
            statusCode: responseStatusCode,
            httpVersion: "HTTP/1.1",
            headerFields: responseHeaders
        )!
        return (responseData, response)
    }
}

/// Simple synchronized storage for captured requests.
private final class RequestStorage: @unchecked Sendable {
    private let queue = DispatchQueue(label: "MockHTTPSession.requests")
    private var _requests: [URLRequest] = []

    var requests: [URLRequest] {
        queue.sync { _requests }
    }

    func append(_ request: URLRequest) {
        queue.sync { _requests.append(request) }
    }
}
