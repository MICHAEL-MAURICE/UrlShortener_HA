// CloudFront Function (viewer response, cloudfront-js-2.0).
// Browser policy is independent of the edge policy: whatever s-maxage the origin granted CloudFront,
// a tracked redirect must never be reused by the browser, so every repeat click reaches the edge and
// is recorded by the real-time log (cache hit or miss).
function handler(event) {
    var response = event.response;
    var status = response.statusCode;
    if (status >= 300 && status < 400) {
        response.headers['cache-control'] = { value: 'private, no-store' };
    }
    return response;
}
