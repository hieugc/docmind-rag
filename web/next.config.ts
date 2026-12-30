import type { NextConfig } from "next";

const isStaticExport = process.env.DOCMIND_STATIC_EXPORT === "1";

const nextConfig: NextConfig = {
  output: isStaticExport
    ? "export"
    : process.env.DOCMIND_STANDALONE === "1"
      ? "standalone"
      : undefined,
  ...(isStaticExport
    ? { images: { unoptimized: true } }
    : {
        cacheComponents: true,
        partialPrefetching: true,
        async headers() {
          return [
            {
              source: "/:path*",
              headers: [
                { key: "X-Frame-Options", value: "DENY" },
                { key: "X-Content-Type-Options", value: "nosniff" },
                { key: "Referrer-Policy", value: "no-referrer" },
              ],
            },
          ];
        },
      }),
  turbopack: {
    rules: {
      "*.css": {
        loaders: ["@tailwindcss/turbopack"],
        as: "*.css",
      },
    },
  },
};

export default nextConfig;
