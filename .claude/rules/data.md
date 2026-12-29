---
paths:
  - "src/**"
  - "tests/**"
---

# EF Core and retrieval

- Test migrations and queries on every supported EF Core version.
- Retrieval always joins through the source entity. Each new search path has a tenant isolation test with two tenants.
- SQL values are parameters, never concatenated.
- Test data is synthetic.
