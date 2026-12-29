#if os(macOS)
import AppKit
import XCTest
@testable import D1V

final class VisualGuideTests: XCTestCase {
    private let geometry = ComputerImageGeometry(windowFrame: CGRect(x: -2048, y: 100, width: 2048, height: 1024), maxSide: 1024)

    func testScreenshotCoordinatesAndVisionOrigin() throws {
        let picture = try XCTUnwrap(VisualGuide.Picture(Data(), geometry, 12))
        let pixels = VisualGuide.pixels(CGRect(x: 0.25, y: 0.75, width: 0.125, height: 0.125), in: geometry.imageSize)
        XCTAssertEqual(pixels, CGRect(x: 256, y: 64, width: 128, height: 64))
        XCTAssertEqual(picture.local(pixels), CGRect(x: 512, y: 128, width: 256, height: 128))
        XCTAssertNil(picture.local(CGRect(x: 1010, y: 0, width: 20, height: 20)))
        XCTAssertNil(VisualGuide.Picture(Data(), geometry, nil))
    }

    func testGuideRectRequiresFourBoundedNumbers() {
        XCTAssertEqual(VisualGuide.rect([2, 3, 4, 5]), CGRect(x: 2, y: 3, width: 4, height: 5))
        let invalid: [JSONValue] = [[0, 1, 2], [0, 0, 4, 5, 6], ["0", 0, 10, 10], [-1, 0, 10, 10],
                                    [0, 0, 0, 16], [0, 0, .number(.infinity), 10], [0, 0, 12, 5000]]
        for value in invalid { XCTAssertNil(VisualGuide.rect(value)) }
        let schema = ComputerUseRules.descriptors.first { $0.name == ComputerUseRules.snapshot }?.parameters
        XCTAssertEqual(schema?["properties"]?["guideRect"]?["type"]?.stringValue, "array")
    }

    func testOCRRejectsPartialAndDuplicateMatches() {
        let box = CGRect(x: 1, y: 2, width: 16, height: 12)
        let label = VisualGuide.Observation(name: "下一步 Next", pixels: box)
        XCTAssertEqual(VisualGuide.match("下一步next", in: [label]), box)
        XCTAssertNil(VisualGuide.match("下一步", in: [label]))
        XCTAssertNil(VisualGuide.match("下一步next", in: [label, label]))
        XCTAssertNil(VisualGuide.match("", in: [label]))
    }

    @MainActor
    func testOnlyCurrentSessionAndProcessCanReusePicture() throws {
        let guide = ScreenGuide()
        let picture = try XCTUnwrap(VisualGuide.Picture(Data(), geometry, 12))
        guide.remember(picture, for: "a", pid: 1234)
        XCTAssertEqual(guide.reference(for: "a", pid: 1234)?.window, 12)
        XCTAssertNil(guide.reference(for: "a", pid: 1235))
        XCTAssertNil(guide.reference(for: "b", pid: 1234))
        guide.end("a")
        XCTAssertNil(guide.reference(for: "a", pid: 1234))
        guide.remember(picture, for: "b", pid: 1234)
        guide.reset()
        XCTAssertNil(guide.reference(for: "b", pid: 1234))
    }

    func testIconPatchIgnoresChangesElsewhere() throws {
        let context = try XCTUnwrap(CGContext(data: nil, width: 128, height: 64, bitsPerComponent: 8, bytesPerRow: 512,
                                              space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue))
        let rect = CGRect(x: 0, y: 0, width: 64, height: 64)
        func sample() throws -> [UInt8] {
            let image = try XCTUnwrap(context.makeImage())
            let data = try XCTUnwrap(NSBitmapImageRep(cgImage: image).representation(using: .jpeg, properties: [:]))
            return try XCTUnwrap(VisualGuide.patch(data, rect: rect))
        }
        context.setFillColor(gray: 1, alpha: 1)
        context.fill(CGRect(x: 0, y: 0, width: 128, height: 64))
        let white = try sample()
        context.setFillColor(gray: 0, alpha: 1)
        context.fill(rect.offsetBy(dx: 64, dy: 0))
        XCTAssertTrue(VisualGuide.same(white, try sample()))
        context.fill(rect)
        XCTAssertFalse(VisualGuide.same(white, try sample()))
    }
}
#endif
