import type { Metadata } from "next";
import "./globals.css";

export const metadata: Metadata = {
  title: "DocMind RAG — Enterprise Knowledge Base",
  description: "Hybrid .NET 10 + pgvector + Microsoft.Extensions.AI RAG Assistant",
};

export default function RootLayout({
  children,
}: Readonly<{
  children: React.ReactNode;
}>) {
  return (
    <html lang="en" className="dark">
      <head>
        <meta name="color-scheme" content="dark light" />
      </head>
      <body className="bg-zinc-950 text-zinc-100 antialiased selection:bg-indigo-500/30">
        {children}
      </body>
    </html>
  );
}
