@description('Location of all resources')
param location string

param apiManagementServiceName string

@description('Specify the SKU of the new Azure Managed Redis instance.')
param redisCacheSKU string = 'Balanced_B0'

// Azure Cache for Redis is retired for new instances, so the sample deploys Azure Managed Redis.
resource redisCache 'Microsoft.Cache/redisEnterprise@2025-07-01' = {
  name: '${apiManagementServiceName}-cache'
  location: location
  sku: {
    name: redisCacheSKU
  }
  properties: {
    minimumTlsVersion: '1.2'
    highAvailability: 'Disabled'
    publicNetworkAccess: 'Enabled'
  }
}

resource redisDatabase 'Microsoft.Cache/redisEnterprise/databases@2025-07-01' = {
  parent: redisCache
  name: 'default'
  properties: {
    clientProtocol: 'Encrypted'
    port: 10000
    clusteringPolicy: 'EnterpriseCluster'
    evictionPolicy: 'VolatileLRU'
    // The sample connects with connection strings that contain an access key.
    accessKeysAuthentication: 'Enabled'
  }
}

// Access keys are listed on the database, and clients connect on the database port.
output redisApiVersion string = redisDatabase.apiVersion
output redisCacheHostName string = '${redisCache.properties.hostName}:${redisDatabase.properties.port}'
output redisCacheId string = redisDatabase.id
