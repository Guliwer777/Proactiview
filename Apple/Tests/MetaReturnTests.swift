#if os(iOS)
import XCTest
@testable import Proactiview

final class MetaReturnTests: XCTestCase {
    func testUniversalLinkScope() throws {
        let callback = "https://proactiview.github.io/meta/return"
        for suffix in ["", "?state=example", "/camera?state=example"] {
            let url = try XCTUnwrap(URL(string: callback + suffix))
            XCTAssertTrue(MetaReturn.accepts(url, callback: callback))
        }
        for value in ["proactiview://start", "http://proactiview.github.io/meta/return",
                      "https://example.org/meta/return", callback + "ed", callback + "/../start",
                      "https://proactiview.github.io:8080/meta/return"] {
            let url = try XCTUnwrap(URL(string: value))
            XCTAssertFalse(MetaReturn.accepts(url, callback: callback))
        }
    }
}
#endif
